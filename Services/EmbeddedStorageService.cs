using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ImeiStudio.Models;

namespace ImeiStudio.Services
{
    public class EmbeddedPackage
    {
        public bool IsDarkTheme { get; set; } = true;
        public byte[]? VaultData { get; set; }
        public List<TacPreset>? TacPresets { get; set; }
        public string? PinHash { get; set; }
        public bool PinLockOnStartup { get; set; } = false;
        public bool PinLockVaultTab { get; set; } = true;
        public bool GoogleDriveAutoUpload { get; set; } = true;
        public DateTime? LastDailyScanDate { get; set; }
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// Remofix Taşınabilir Gömülü Depolama Servisi
    /// Verileri (Şifreli IMEI Kasası, Tema Tercihi, TAC Rehberi ve PIN Kilidi) harici AppData
    /// veya yerel klasörlerde dosya oluşturmadan doğrudan çalışan Remofix.exe üzerinde taşır.
    /// </summary>
    public static class EmbeddedStorageService
    {
        /// <summary>
        /// Geçerli oturumda doğrulanan aktif PIN kodu (bellekte geçici tutulur, diske açık yazılmaz).
        /// Kasa yedeklerinin (.rfbak) kullanıcıya özel mühürlenmesinde ve çözülmesinde kullanılır.
        /// </summary>
        public static string? CurrentSessionPin { get; set; }

        private const string PinHashPrefixV1 = "PBKDF2$v1$";
        private const int PinPbkdf2Iterations = 100_000;

        public static string ComputePinHash(string pin)
        {
            byte[] salt = new byte[16];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(salt);
            }

            byte[] pinBytes = Encoding.UTF8.GetBytes((pin ?? string.Empty).Trim());
            byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
                pinBytes,
                salt,
                PinPbkdf2Iterations,
                HashAlgorithmName.SHA256,
                32);

            return $"{PinHashPrefixV1}{Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
        }

        public static bool VerifyPin(string inputPin)
        {
            var pkg = LoadPackage();
            if (string.IsNullOrEmpty(pkg.PinHash)) return true;

            string trimmedInput = (inputPin ?? string.Empty).Trim();

            // Yeni PBKDF2-SHA256 formatı: PBKDF2$v1$<saltBase64>$<hashBase64>
            if (pkg.PinHash.StartsWith(PinHashPrefixV1, StringComparison.Ordinal))
            {
                try
                {
                    string[] parts = pkg.PinHash.Split('$');
                    if (parts.Length != 4) return false;

                    byte[] salt = Convert.FromBase64String(parts[2]);
                    byte[] expectedHash = Convert.FromBase64String(parts[3]);
                    byte[] actualHash = Rfc2898DeriveBytes.Pbkdf2(
                        Encoding.UTF8.GetBytes(trimmedInput),
                        salt,
                        PinPbkdf2Iterations,
                        HashAlgorithmName.SHA256,
                        expectedHash.Length);

                    return CryptographicOperations.FixedTimeEquals(expectedHash, actualHash);
                }
                catch
                {
                    return false;
                }
            }

            // Eski SHA-256 hex formatıyla geriye uyumluluk; doğrulama başarılı olursa PBKDF2'ye yükselt
            try
            {
                byte[] expectedLegacyHash = Convert.FromHexString(pkg.PinHash);
                byte[] legacyInputBytes = Encoding.UTF8.GetBytes("RF_PIN_SALT_2026::" + trimmedInput);
                byte[] actualLegacyHash = SHA256.HashData(legacyInputBytes);

                if (CryptographicOperations.FixedTimeEquals(expectedLegacyHash, actualLegacyHash))
                {
                    pkg.PinHash = ComputePinHash(trimmedInput);
                    SavePackage(pkg);
                    return true;
                }
            }
            catch { }

            return false;
        }

        public static bool HasPinConfigured()
        {
            var pkg = LoadPackage();
            return !string.IsNullOrEmpty(pkg.PinHash);
        }

        /// <summary>
        /// Şifremi Unuttum sıfırlaması: Tüm kasa verilerini ve PIN kilidini tamamen siler.
        /// </summary>
        public static void ResetAllVaultAndPin()
        {
            var pkg = LoadPackage();
            pkg.VaultData = null;
            pkg.PinHash = null;
            pkg.PinLockOnStartup = false;
            pkg.PinLockVaultTab = false;
            pkg.TacPresets = null;
            CurrentSessionPin = null;
            SavePackage(pkg);
        }
        private static readonly byte[] MagicFooter = Encoding.ASCII.GetBytes("<<RF_PAYLOAD_V1"); // 15 bytes
        private static readonly byte[] MagicTag = Encoding.ASCII.GetBytes("RFEND!");          // 6 bytes
        // Footer: 15 bytes (MagicFooter) + 4 bytes (payload length) + 6 bytes (MagicTag) = 25 bytes

        private static EmbeddedPackage? _currentPackage;
        private static readonly object _syncLock = new();
        private static readonly HashSet<string> _registeredCleanupPaths = new(StringComparer.OrdinalIgnoreCase);
        private static string? _cachedExePath;

        public static string GetExecutablePath()
        {
            if (_cachedExePath != null) return _cachedExePath;

            string? path = null;
            try
            {
                path = Process.GetCurrentProcess().MainModule?.FileName;
            }
            catch { }

            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                path = Environment.ProcessPath;
            }

            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Remofix.exe");
            }

            _cachedExePath = Path.GetFullPath(path);
            return _cachedExePath;
        }

        public static void Initialize()
        {
            CleanupOldTempFiles();
            LoadPackage();
        }

        public static void CleanupOldTempFiles()
        {
            try
            {
                string exePath = GetExecutablePath();
                string dir = Path.GetDirectoryName(exePath)!;
                string tmpPath = exePath + ".tmp";

                if (File.Exists(tmpPath))
                {
                    try { File.Delete(tmpPath); } catch { }
                }

                // Ayrıca dizindeki eski remofix*.tmp, *.old.*.tmp ve *.new dosyalarını temizle
                foreach (var pattern in new[] { "*.tmp", "*.new" })
                {
                    foreach (var f in Directory.GetFiles(dir, pattern))
                    {
                        if (Path.GetFileName(f).StartsWith("Remofix", StringComparison.OrdinalIgnoreCase))
                        {
                            try { File.Delete(f); } catch { }
                        }
                    }
                }
            }
            catch { }
        }

        public static EmbeddedPackage LoadPackage()
        {
            lock (_syncLock)
            {
                if (_currentPackage != null)
                {
                    return _currentPackage;
                }

                string exePath = GetExecutablePath();
                _currentPackage = ReadPackageFromExe(exePath);

                if (_currentPackage == null)
                {
                    // Exe içinde henüz veri yoksa (ilk derleme), eski AppData veya Data klasöründen taşıma yap
                    _currentPackage = MigrateFromExternalStorage();
                    if (_currentPackage != null && _currentPackage.VaultData != null)
                    {
                        // İlk kez exe içine yaz
                        SavePackage(_currentPackage);
                    }
                    else
                    {
                        _currentPackage = new EmbeddedPackage { IsDarkTheme = true };
                    }
                }

                return _currentPackage;
            }
        }

        private static EmbeddedPackage? ReadPackageFromExe(string exePath)
        {
            try
            {
                if (!File.Exists(exePath)) return null;

                using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                long footerSize = MagicFooter.Length + 4 + MagicTag.Length; // 15 + 4 + 6 = 25
                if (fs.Length <= footerSize) return null;

                fs.Seek(fs.Length - footerSize, SeekOrigin.Begin);

                byte[] footerBytes = new byte[MagicFooter.Length];
                fs.Read(footerBytes, 0, footerBytes.Length);

                byte[] lenBytes = new byte[4];
                fs.Read(lenBytes, 0, 4);
                int payloadLen = BitConverter.ToInt32(lenBytes, 0);

                byte[] tagBytes = new byte[MagicTag.Length];
                fs.Read(tagBytes, 0, tagBytes.Length);

                string ftrStr = Encoding.ASCII.GetString(footerBytes);
                string tagStr = Encoding.ASCII.GetString(tagBytes);

                if (ftrStr == "<<RF_PAYLOAD_V1" && tagStr == "RFEND!" && payloadLen > 0 && payloadLen < (fs.Length - footerSize))
                {
                    fs.Seek(fs.Length - footerSize - payloadLen, SeekOrigin.Begin);
                    byte[] payloadBytes = new byte[payloadLen];
                    fs.Read(payloadBytes, 0, payloadLen);

                    string json = Encoding.UTF8.GetString(payloadBytes);
                    return JsonSerializer.Deserialize<EmbeddedPackage>(json);
                }
            }
            catch { }

            return null;
        }

        public static bool SavePackage(EmbeddedPackage package)
        {
            lock (_syncLock)
            {
                _currentPackage = package;
                package.UpdatedAt = DateTime.UtcNow;

                string exePath = GetExecutablePath();
                if (!File.Exists(exePath)) return false;

                string newPath = exePath + ".new";
                string oldPath = $"{exePath}.old.{Environment.ProcessId}.tmp";
                if (File.Exists(oldPath))
                {
                    oldPath = $"{exePath}.old.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                }

                try
                {
                    string json = JsonSerializer.Serialize(package);
                    byte[] payloadBytes = Encoding.UTF8.GetBytes(json);

                    long footerSize = MagicFooter.Length + 4 + MagicTag.Length;
                    long baseLength = GetBaseExeLength(exePath, footerSize);

                    // Güvenlik doğrulaması: Taban PE / bundle boyutu makul sınırın altında olamaz
                    if (baseLength <= 65536)
                    {
                        Debug.WriteLine($"EmbeddedStorageService Save Aborted: Invalid baseLength={baseLength}");
                        return false;
                    }

                    // 1. Önce geçici .new dosyasına eksiksiz yaz ve diske flush et
                    if (File.Exists(newPath))
                    {
                        try { File.Delete(newPath); } catch { }
                    }

                    using (var src = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var dst = new FileStream(newPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        byte[] buffer = new byte[81920];
                        long remaining = baseLength;
                        while (remaining > 0)
                        {
                            int toRead = (int)Math.Min(buffer.Length, remaining);
                            int read = src.Read(buffer, 0, toRead);
                            if (read <= 0) break;
                            dst.Write(buffer, 0, read);
                            remaining -= read;
                        }

                        if (remaining != 0)
                        {
                            throw new IOException("Temel uygulama dosyası eksiksiz kopyalanamadı.");
                        }

                        dst.Write(payloadBytes, 0, payloadBytes.Length);
                        dst.Write(MagicFooter, 0, MagicFooter.Length);
                        dst.Write(BitConverter.GetBytes(payloadBytes.Length), 0, 4);
                        dst.Write(MagicTag, 0, MagicTag.Length);
                        dst.Flush(true);
                    }

                    // 2. Yazılan .new dosyasının boyutunu ve okunabilirliğini doğrula
                    long expectedLen = baseLength + payloadBytes.Length + footerSize;
                    if (new FileInfo(newPath).Length != expectedLen || ReadPackageFromExe(newPath) == null)
                    {
                        try { File.Delete(newPath); } catch { }
                        return false;
                    }

                    // 3. Atomik değişim (doğrudan veya kilitli çalışan exe üzerinden rollback korumalı)
                    try
                    {
                        File.Move(newPath, exePath, overwrite: true);
                        return true;
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        File.Move(exePath, oldPath);
                        try
                        {
                            File.Move(newPath, exePath);
                        }
                        catch
                        {
                            // Rollback: Eski çalışan dosyayı mutlaka yerine geri al
                            try
                            {
                                if (!File.Exists(exePath) && File.Exists(oldPath))
                                {
                                    File.Move(oldPath, exePath);
                                }
                            }
                            catch { }
                            throw;
                        }

                        RegisterExitCleaner(oldPath);
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"EmbeddedStorageService Save Error: {ex.Message}");
                    try
                    {
                        if (File.Exists(newPath)) File.Delete(newPath);
                    }
                    catch { }
                    return false;
                }
            }
        }

        private static long GetBaseExeLength(string exePath, long footerSize)
        {
            try
            {
                using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Length <= footerSize) return fs.Length;

                fs.Seek(fs.Length - footerSize, SeekOrigin.Begin);
                byte[] footerBytes = new byte[MagicFooter.Length];
                fs.Read(footerBytes, 0, footerBytes.Length);

                byte[] lenBytes = new byte[4];
                fs.Read(lenBytes, 0, 4);
                int payloadLen = BitConverter.ToInt32(lenBytes, 0);

                byte[] tagBytes = new byte[MagicTag.Length];
                fs.Read(tagBytes, 0, tagBytes.Length);

                if (Encoding.ASCII.GetString(footerBytes) == "<<RF_PAYLOAD_V1" &&
                    Encoding.ASCII.GetString(tagBytes) == "RFEND!" &&
                    payloadLen > 0 &&
                    payloadLen < (fs.Length - footerSize))
                {
                    return fs.Length - (payloadLen + footerSize);
                }

                return fs.Length;
            }
            catch
            {
                return new FileInfo(exePath).Length;
            }
        }

        private static void RegisterExitCleaner(string tmpPath)
        {
            if (string.IsNullOrEmpty(tmpPath) || !_registeredCleanupPaths.Add(tmpPath))
            {
                return;
            }

            AppDomain.CurrentDomain.ProcessExit += (s, e) =>
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };
                    psi.ArgumentList.Add("-NoProfile");
                    psi.ArgumentList.Add("-NonInteractive");
                    psi.ArgumentList.Add("-WindowStyle");
                    psi.ArgumentList.Add("Hidden");
                    psi.ArgumentList.Add("-Command");
                    psi.ArgumentList.Add("Start-Sleep -Seconds 2; Remove-Item -LiteralPath $args[0] -Force -ErrorAction SilentlyContinue");
                    psi.ArgumentList.Add(tmpPath);

                    Process.Start(psi);
                }
                catch { }
            };
        }

        private static EmbeddedPackage? MigrateFromExternalStorage()
        {
            try
            {
                byte[]? vaultData = null;
                bool isDark = true;

                // 1. LocalAppData kontrol et
                string appDataVault = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Remofix", "remofix_vault.dat");
                string appDataTheme = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Remofix", "theme.cfg");

                if (File.Exists(appDataVault))
                {
                    vaultData = File.ReadAllBytes(appDataVault);
                }
                if (File.Exists(appDataTheme) && bool.TryParse(File.ReadAllText(appDataTheme).Trim(), out bool d))
                {
                    isDark = d;
                }

                // 2. BaseDirectory / Data klasörü kontrol et
                if (vaultData == null)
                {
                    string oldVault = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Data", "remofix_vault.dat");
                    if (File.Exists(oldVault))
                    {
                        vaultData = File.ReadAllBytes(oldVault);
                    }
                }

                if (vaultData != null)
                {
                    // Yalnızca eski taşınan dosyaları temizle; GoogleDriveAuth klasörüne asla dokunma
                    try
                    {
                        if (File.Exists(appDataVault)) File.Delete(appDataVault);
                        if (File.Exists(appDataTheme)) File.Delete(appDataTheme);
                    }
                    catch { }

                    return new EmbeddedPackage
                    {
                        IsDarkTheme = isDark,
                        VaultData = vaultData
                    };
                }
            }
            catch { }

            return null;
        }
    }
}
