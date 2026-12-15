using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ImeiStudio.Models;

namespace ImeiStudio.Services
{
    /// <summary>
    /// RemoFix Yerel Güvenli Kasa Depolama Servisi
    /// Dışarıdan herhangi bir veritabanı (SQL Server, MySQL, SQLite vb.) gerektirmeden,
    /// tamamen yerel olarak AES-256-CBC ve HMAC-SHA256 bütünlük doğrulaması ile
    /// şifreli kayıt tutar. PIN tanımlıysa ana kasa verisi v2 formatında kullanıcı PIN'i ile şifrelenir.
    /// </summary>
    public class VaultStorageService
    {
        private static readonly byte[] MagicHeader = Encoding.ASCII.GetBytes("RFVK"); // RemoFix Vault Key
        private const byte FormatVersionV1 = 1; // Master-key encrypted (PIN tanımlı değilken)
        private const byte FormatVersionV2 = 2; // PIN PBKDF2 + Master pepper encrypted
        private const int VaultPbkdf2Iterations = 100_000;

        // Dahili türetilmiş 256-bit AES şifreleme ve HMAC anahtarları (Pepper / v1 anahtarı)
        private static readonly byte[] EncryptionKey = new byte[32]
        {
            0x4B, 0x72, 0x65, 0x6D, 0x6F, 0x46, 0x69, 0x78,
            0x53, 0x65, 0x63, 0x75, 0x72, 0x65, 0x56, 0x61,
            0x75, 0x6C, 0x74, 0x4B, 0x65, 0x79, 0x32, 0x30,
            0x32, 0x36, 0x24, 0x23, 0x21, 0x5F, 0x9A, 0xBC
        };

        private static readonly byte[] HmacKey = new byte[32]
        {
            0x9F, 0x8E, 0x7D, 0x6C, 0x5B, 0x4A, 0x39, 0x28,
            0x17, 0x06, 0xF5, 0xE4, 0xD3, 0xC2, 0xB1, 0xA0,
            0x52, 0x65, 0x6D, 0x6F, 0x46, 0x69, 0x78, 0x48,
            0x6D, 0x61, 0x63, 0x41, 0x75, 0x74, 0x68, 0x31
        };

        public VaultStorageService()
        {
        }

        public string VaultFilePath => EmbeddedStorageService.GetExecutablePath();

        public List<ImeiRecord> LoadVault() => LoadVault(out _);

        /// <summary>
        /// Kasa kayıtlarını Remofix.exe içerisindeki gömülü şifreli paketten yükler ve çözer.
        /// PIN tanımlıysa ve henüz girilmemişse isLockedByPin = true döner ve mevcut veriyi bozmaz.
        /// </summary>
        public List<ImeiRecord> LoadVault(out bool isLockedByPin)
        {
            isLockedByPin = false;
            try
            {
                var pkg = EmbeddedStorageService.LoadPackage();
                byte[]? rawFileBytes = pkg.VaultData;

                if (rawFileBytes == null || rawFileBytes.Length < 69)
                {
                    return new List<ImeiRecord>();
                }

                // 1. Sihirli Başlık Kontrolü (RFVK)
                for (int i = 0; i < MagicHeader.Length; i++)
                {
                    if (rawFileBytes[i] != MagicHeader[i])
                    {
                        return new List<ImeiRecord>();
                    }
                }

                byte version = rawFileBytes[4];
                string? sessionPin = EmbeddedStorageService.CurrentSessionPin;
                bool hasPin = EmbeddedStorageService.HasPinConfigured();

                // PIN tanımlıysa ve oturum PIN'i henüz girilmediyse v1 de olsa v2 de olsa açma
                if ((hasPin || version == FormatVersionV2) && string.IsNullOrEmpty(sessionPin))
                {
                    isLockedByPin = true;
                    return new List<ImeiRecord>();
                }

                byte[] aesKey, hmacKey, iv, fileHmac, cipherBytes, hmacInput;

                if (version == FormatVersionV2)
                {
                    // Düzen: Magic(4) + Ver(1) + Salt(16) + IV(16) + HMAC(32) + Cipher(N) = 69 + N
                    if (rawFileBytes.Length < 85) return new List<ImeiRecord>();

                    byte[] salt = new byte[16];
                    Buffer.BlockCopy(rawFileBytes, 5, salt, 0, 16);

                    iv = new byte[16];
                    Buffer.BlockCopy(rawFileBytes, 21, iv, 0, 16);

                    fileHmac = new byte[32];
                    Buffer.BlockCopy(rawFileBytes, 37, fileHmac, 0, 32);

                    int cipherLength = rawFileBytes.Length - 69;
                    cipherBytes = new byte[cipherLength];
                    Buffer.BlockCopy(rawFileBytes, 69, cipherBytes, 0, cipherLength);

                    (aesKey, hmacKey) = DeriveKeysFromPin(sessionPin!, salt);

                    hmacInput = new byte[salt.Length + iv.Length + cipherBytes.Length];
                    Buffer.BlockCopy(salt, 0, hmacInput, 0, salt.Length);
                    Buffer.BlockCopy(iv, 0, hmacInput, salt.Length, iv.Length);
                    Buffer.BlockCopy(cipherBytes, 0, hmacInput, salt.Length + iv.Length, cipherBytes.Length);
                }
                else if (version == FormatVersionV1)
                {
                    // Düzen: Magic(4) + Ver(1) + IV(16) + HMAC(32) + Cipher(N) = 53 + N
                    iv = new byte[16];
                    Buffer.BlockCopy(rawFileBytes, 5, iv, 0, 16);

                    fileHmac = new byte[32];
                    Buffer.BlockCopy(rawFileBytes, 21, fileHmac, 0, 32);

                    int cipherLength = rawFileBytes.Length - 53;
                    cipherBytes = new byte[cipherLength];
                    Buffer.BlockCopy(rawFileBytes, 53, cipherBytes, 0, cipherLength);

                    aesKey = EncryptionKey;
                    hmacKey = HmacKey;

                    hmacInput = new byte[iv.Length + cipherBytes.Length];
                    Buffer.BlockCopy(iv, 0, hmacInput, 0, iv.Length);
                    Buffer.BlockCopy(cipherBytes, 0, hmacInput, iv.Length, cipherBytes.Length);
                }
                else
                {
                    return new List<ImeiRecord>();
                }

                // 3. HMAC Bütünlük Doğrulaması
                using (var hmac = new HMACSHA256(hmacKey))
                {
                    byte[] computedHmac = hmac.ComputeHash(hmacInput);
                    if (!CryptographicOperations.FixedTimeEquals(fileHmac, computedHmac))
                    {
                        if (version == FormatVersionV2)
                        {
                            isLockedByPin = true;
                        }
                        return new List<ImeiRecord>();
                    }
                }

                // 4. AES-256 Deşifreleme
                byte[] plainBytes;
                using (var aes = Aes.Create())
                {
                    aes.Key = aesKey;
                    aes.IV = iv;
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;

                    using var decryptor = aes.CreateDecryptor();
                    using var ms = new MemoryStream();
                    using (var cs = new CryptoStream(ms, decryptor, CryptoStreamMode.Write))
                    {
                        cs.Write(cipherBytes, 0, cipherBytes.Length);
                        cs.FlushFinalBlock();
                    }
                    plainBytes = ms.ToArray();
                }

                string json = Encoding.UTF8.GetString(plainBytes);
                var records = JsonSerializer.Deserialize<List<ImeiRecord>>(json) ?? new List<ImeiRecord>();

                // Eski v1 kasası + aktif PIN varsa otomatik olarak PIN mühürlü v2 formatına yükselt
                if (version == FormatVersionV1 && hasPin && !string.IsNullOrEmpty(sessionPin))
                {
                    SaveVault(records);
                }

                return records;
            }
            catch
            {
                return new List<ImeiRecord>();
            }
        }

        /// <summary>
        /// Kasa kayıtlarını AES-256 ile şifreleyip HMAC bütünlük kodu ekleyerek Remofix.exe içerisine gömer.
        /// PIN tanımlıysa v2 (PBKDF2-PIN + Master Pepper) formatını kullanır.
        /// </summary>
        public bool SaveVault(IEnumerable<ImeiRecord> records)
        {
            try
            {
                bool hasPin = EmbeddedStorageService.HasPinConfigured();
                string? sessionPin = EmbeddedStorageService.CurrentSessionPin;

                // PIN tanımlı olduğu halde oturum PIN'i yoksa şifresiz v1 formatına düşürmeyi reddet
                if (hasPin && string.IsNullOrEmpty(sessionPin))
                {
                    return false;
                }

                var list = new List<ImeiRecord>(records);
                string json = JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = false });
                byte[] plainBytes = Encoding.UTF8.GetBytes(json);

                bool useV2 = hasPin && !string.IsNullOrEmpty(sessionPin);
                byte[] salt = Array.Empty<byte>();
                byte[] aesKey, hmacKey;

                if (useV2)
                {
                    salt = new byte[16];
                    using (var rng = RandomNumberGenerator.Create())
                    {
                        rng.GetBytes(salt);
                    }
                    (aesKey, hmacKey) = DeriveKeysFromPin(sessionPin!, salt);
                }
                else
                {
                    aesKey = EncryptionKey;
                    hmacKey = HmacKey;
                }

                byte[] iv = new byte[16];
                using (var rng = RandomNumberGenerator.Create())
                {
                    rng.GetBytes(iv);
                }

                byte[] cipherBytes;
                using (var aes = Aes.Create())
                {
                    aes.Key = aesKey;
                    aes.IV = iv;
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;

                    using var encryptor = aes.CreateEncryptor();
                    using var ms = new MemoryStream();
                    using (var cs = new CryptoStream(ms, encryptor, CryptoStreamMode.Write))
                    {
                        cs.Write(plainBytes, 0, plainBytes.Length);
                        cs.FlushFinalBlock();
                    }
                    cipherBytes = ms.ToArray();
                }

                // HMAC Hesabı
                byte[] computedHmac;
                using (var hmac = new HMACSHA256(hmacKey))
                {
                    byte[] toHash = new byte[salt.Length + iv.Length + cipherBytes.Length];
                    if (salt.Length > 0)
                    {
                        Buffer.BlockCopy(salt, 0, toHash, 0, salt.Length);
                    }
                    Buffer.BlockCopy(iv, 0, toHash, salt.Length, iv.Length);
                    Buffer.BlockCopy(cipherBytes, 0, toHash, salt.Length + iv.Length, cipherBytes.Length);
                    computedHmac = hmac.ComputeHash(toHash);
                }

                // Tam Kasa Paketi
                using var outStream = new MemoryStream();
                outStream.Write(MagicHeader, 0, MagicHeader.Length);
                outStream.WriteByte(useV2 ? FormatVersionV2 : FormatVersionV1);
                if (useV2)
                {
                    outStream.Write(salt, 0, salt.Length);
                }
                outStream.Write(iv, 0, iv.Length);
                outStream.Write(computedHmac, 0, computedHmac.Length);
                outStream.Write(cipherBytes, 0, cipherBytes.Length);

                byte[] finalVaultBytes = outStream.ToArray();

                // Remofix.exe içine gömülü olarak kaydet
                var pkg = EmbeddedStorageService.LoadPackage();
                pkg.VaultData = finalVaultBytes;
                return EmbeddedStorageService.SavePackage(pkg);
            }
            catch
            {
                return false;
            }
        }

        private static (byte[] aesKey, byte[] hmacKey) DeriveKeysFromPin(string pin, byte[] salt)
        {
            byte[] pinBytes = Encoding.UTF8.GetBytes(pin.Trim());
            byte[] derived = Rfc2898DeriveBytes.Pbkdf2(
                pinBytes,
                salt,
                VaultPbkdf2Iterations,
                HashAlgorithmName.SHA256,
                64);

            byte[] aesKey = new byte[32];
            byte[] hmacKey = new byte[32];
            Buffer.BlockCopy(derived, 0, aesKey, 0, 32);
            Buffer.BlockCopy(derived, 32, hmacKey, 0, 32);

            for (int i = 0; i < 32; i++)
            {
                aesKey[i] ^= EncryptionKey[i];
                hmacKey[i] ^= HmacKey[i];
            }

            return (aesKey, hmacKey);
        }
    }
}
