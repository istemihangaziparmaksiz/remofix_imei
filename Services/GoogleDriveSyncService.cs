using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Google.Apis.Util.Store;
using Newtonsoft.Json;

namespace ImeiStudio.Services
{
    public class DriveCloudBackupItem
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public long? Size { get; set; }
        public DateTime? CreatedTime { get; set; }
        public string DisplaySize => $"{Math.Max(1, (Size ?? 0) / 1024)} KB";
        public string DisplayDate => CreatedTime?.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss") ?? "-";
    }

    /// <summary>
    /// Windows DPAPI ile şifrelenmiş OAuth jeton deposu.
    /// Diskteki jeton dosyaları yalnızca geçerli Windows kullanıcısı tarafından çözülebilir.
    /// </summary>
    public class ProtectedFileDataStore : IDataStore
    {
        private static readonly byte[] MagicPrefix = Encoding.ASCII.GetBytes("RFDP1");
        private readonly string _folderPath;

        public ProtectedFileDataStore(string folderPath)
        {
            _folderPath = folderPath;
            if (!Directory.Exists(_folderPath))
            {
                Directory.CreateDirectory(_folderPath);
            }
        }

        private string GetFilePath<T>(string key)
        {
            string rawName = $"{typeof(T).FullName ?? typeof(T).Name}-{key}";
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                rawName = rawName.Replace(c, '_');
            }
            if (rawName.Length > 120)
            {
                byte[] hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(rawName));
                rawName = $"{typeof(T).Name}-{Convert.ToHexString(hash)}";
                foreach (char c in Path.GetInvalidFileNameChars())
                {
                    rawName = rawName.Replace(c, '_');
                }
            }
            return Path.Combine(_folderPath, rawName);
        }

        public Task StoreAsync<T>(string key, T value)
        {
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("Key cannot be empty.", nameof(key));

            string path = GetFilePath<T>(key);
            string json = JsonConvert.SerializeObject(value);
            byte[] plainBytes = Encoding.UTF8.GetBytes(json);
            byte[] protectedBytes = DpapiHelper.Protect(plainBytes);

            byte[] output = new byte[MagicPrefix.Length + protectedBytes.Length];
            Buffer.BlockCopy(MagicPrefix, 0, output, 0, MagicPrefix.Length);
            Buffer.BlockCopy(protectedBytes, 0, output, MagicPrefix.Length, protectedBytes.Length);

            File.WriteAllBytes(path, output);
            return Task.CompletedTask;
        }

        public Task DeleteAsync<T>(string key)
        {
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("Key cannot be empty.", nameof(key));

            string path = GetFilePath<T>(key);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            return Task.CompletedTask;
        }

        public Task<T> GetAsync<T>(string key)
        {
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("Key cannot be empty.", nameof(key));

            string path = GetFilePath<T>(key);
            if (!File.Exists(path))
            {
                return Task.FromResult(default(T)!);
            }

            try
            {
                byte[] fileBytes = File.ReadAllBytes(path);
                if (fileBytes.Length > MagicPrefix.Length &&
                    fileBytes.AsSpan(0, MagicPrefix.Length).SequenceEqual(MagicPrefix))
                {
                    byte[] protectedBytes = new byte[fileBytes.Length - MagicPrefix.Length];
                    Buffer.BlockCopy(fileBytes, MagicPrefix.Length, protectedBytes, 0, protectedBytes.Length);
                    byte[] plainBytes = DpapiHelper.Unprotect(protectedBytes);
                    string json = Encoding.UTF8.GetString(plainBytes);
                    return Task.FromResult(JsonConvert.DeserializeObject<T>(json)!);
                }

                // Eski düz-metin token dosyası varsa okuyup DPAPI ile yeniden şifrele
                string legacyJson = Encoding.UTF8.GetString(fileBytes);
                T? legacyValue = JsonConvert.DeserializeObject<T>(legacyJson);
                if (legacyValue != null)
                {
                    StoreAsync(key, legacyValue).GetAwaiter().GetResult();
                    return Task.FromResult(legacyValue);
                }
            }
            catch
            {
                // Bozulmuş veya farklı kullanıcıya ait dosya -> güvenli şekilde geçersiz say
                try { File.Delete(path); } catch { }
            }

            return Task.FromResult(default(T)!);
        }

        public Task ClearAsync()
        {
            if (Directory.Exists(_folderPath))
            {
                foreach (var file in Directory.GetFiles(_folderPath))
                {
                    try { File.Delete(file); } catch { }
                }
            }
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Remofix Akıllı Google Drive Bulut Yedekleme & Senkronizasyon Servisi
    /// Kullanıcının Google Drive hesabında "Remofix_Backups" adlı güvenli bir klasör oluşturur
    /// ve AES-256 + PIN ile mühürlenmiş .rfbak yedeklerini otomatik olarak buluta yükler.
    /// </summary>
    public static class GoogleDriveSyncService
    {
        private const string FolderName = "Remofix_Backups";
        private const string ApplicationName = "Remofix";
        private const string SecretsResourceName = "ImeiStudio.OAuthSecrets.local.json";
        private const string SecretsFileName = "OAuthSecrets.local.json";

        private static readonly string[] Scopes = { DriveService.Scope.DriveFile };
        private static DriveService? _cachedService;
        private static string? _cachedUserEmail;
        private static string? _cachedFolderId;
        private static readonly SemaphoreSlim _authLock = new(1, 1);
        private static readonly SemaphoreSlim _folderLock = new(1, 1);

        private static int _activeUploadCount = 0;
        public static int ActiveUploadCount => Volatile.Read(ref _activeUploadCount);
        public static string? LastUploadError { get; private set; }
        public static event Action<string>? UploadFailed;

        /// <summary>
        /// OAuth kimlik bilgilerini gömülü kaynaktan, yerel yapılandırmadan veya çevre değişkenlerinden yükler.
        /// Açık kaynak kodunda sabit sır tutulmaz.
        /// </summary>
        private static ClientSecrets? LoadClientSecrets()
        {
            // 1. Derleme sırasında gömülen yerel yapılandırma kaynağı
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using Stream? stream = asm.GetManifestResourceStream(SecretsResourceName);
                if (stream != null)
                {
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    var secrets = ParseSecretsJson(reader.ReadToEnd());
                    if (secrets != null) return secrets;
                }
            }
            catch { }

            // 2. Exe yanındaki yerel OAuthSecrets.local.json dosyası
            try
            {
                string? exeDir = Path.GetDirectoryName(EmbeddedStorageService.GetExecutablePath());
                string[] candidates =
                {
                    Path.Combine(exeDir ?? string.Empty, SecretsFileName),
                    Path.Combine(AppDomain.CurrentDomain.BaseDirectory, SecretsFileName)
                };

                foreach (string path in candidates)
                {
                    if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    {
                        var secrets = ParseSecretsJson(File.ReadAllText(path, Encoding.UTF8));
                        if (secrets != null) return secrets;
                    }
                }
            }
            catch { }

            // 3. Çevre değişkenleri
            string? envId = Environment.GetEnvironmentVariable("REMOFIX_GOOGLE_CLIENT_ID");
            string? envSecret = Environment.GetEnvironmentVariable("REMOFIX_GOOGLE_CLIENT_SECRET");
            if (!string.IsNullOrWhiteSpace(envId) && !string.IsNullOrWhiteSpace(envSecret))
            {
                return new ClientSecrets
                {
                    ClientId = envId.Trim(),
                    ClientSecret = envSecret.Trim()
                };
            }

            return null;
        }

        private static ClientSecrets? ParseSecretsJson(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                JsonElement target = root.TryGetProperty("installed", out var installed) ? installed : root;

                string? clientId = target.TryGetProperty("client_id", out var idEl) ? idEl.GetString() : null;
                string? clientSecret = target.TryGetProperty("client_secret", out var secEl) ? secEl.GetString() : null;

                if (!string.IsNullOrWhiteSpace(clientId) &&
                    !string.IsNullOrWhiteSpace(clientSecret) &&
                    !clientId.StartsWith("YOUR_", StringComparison.OrdinalIgnoreCase))
                {
                    return new ClientSecrets
                    {
                        ClientId = clientId.Trim(),
                        ClientSecret = clientSecret.Trim()
                    };
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// OAuth jetonlarının DPAPI ile şifreli olarak saklandığı klasör.
        /// </summary>
        public static string AuthTokenDir
        {
            get
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string path = Path.Combine(localAppData, "Remofix", "GoogleDriveAuth");
                if (!Directory.Exists(path))
                {
                    try { Directory.CreateDirectory(path); } catch { }
                }
                return path;
            }
        }

        public static bool HasStoredCredentials()
        {
            try
            {
                if (!Directory.Exists(AuthTokenDir)) return false;
                return Directory.EnumerateFiles(AuthTokenDir).Any();
            }
            catch
            {
                return false;
            }
        }

        public static async Task<string?> GetConnectedAccountAsync()
        {
            if (!string.IsNullOrEmpty(_cachedUserEmail))
            {
                return _cachedUserEmail;
            }

            if (!HasStoredCredentials())
            {
                return null;
            }

            try
            {
                var service = await GetDriveServiceAsync(allowPrompt: false);
                if (service == null) return null;

                var aboutReq = service.About.Get();
                aboutReq.Fields = "user(emailAddress,displayName)";
                var about = await aboutReq.ExecuteAsync();

                _cachedUserEmail = about.User?.EmailAddress ?? about.User?.DisplayName ?? "Google Hesabı";
                return _cachedUserEmail;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Tarayıcı açarak kullanıcının Google hesabına giriş yapmasını sağlar (2 dk zaman aşımı ve iptal destekli).
        /// </summary>
        public static async Task<(bool success, string? email, string? error)> SignInAsync(CancellationToken ct = default)
        {
            var secrets = LoadClientSecrets();
            if (secrets == null)
            {
                return (false, null, "Google OAuth kimlik bilgileri (OAuthSecrets.local.json) bulunamadı.");
            }

            await _authLock.WaitAsync(ct);
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromMinutes(2));

                var credential = await GoogleWebAuthorizationBroker.AuthorizeAsync(
                    secrets,
                    Scopes,
                    "user",
                    timeoutCts.Token,
                    new ProtectedFileDataStore(AuthTokenDir)
                );

                if (credential == null)
                {
                    return (false, null, "Google kimlik doğrulaması iptal edildi veya başarısız oldu.");
                }

                var service = new DriveService(new BaseClientService.Initializer
                {
                    HttpClientInitializer = credential,
                    ApplicationName = ApplicationName
                });

                var aboutReq = service.About.Get();
                aboutReq.Fields = "user(emailAddress,displayName)";
                var about = await aboutReq.ExecuteAsync(timeoutCts.Token);

                string email = about.User?.EmailAddress ?? about.User?.DisplayName ?? "Google Hesabı";
                _cachedUserEmail = email;
                _cachedService = service;
                _cachedFolderId = null;

                return (true, email, null);
            }
            catch (OperationCanceledException)
            {
                return (false, null, "Google ile giriş zaman aşımına uğradı veya iptal edildi.");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Drive SignIn Error: {ex.Message}");
                return (false, null, ex.Message);
            }
            finally
            {
                _authLock.Release();
            }
        }

        /// <summary>
        /// Google Drive bağlantısını keser ve yerel DPAPI jetonlarını siler.
        /// </summary>
        public static async Task SignOutAsync()
        {
            await _authLock.WaitAsync();
            try
            {
                _cachedService?.Dispose();
                _cachedService = null;
                _cachedUserEmail = null;
                _cachedFolderId = null;

                var store = new ProtectedFileDataStore(AuthTokenDir);
                await store.ClearAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Drive SignOut Error: {ex.Message}");
            }
            finally
            {
                _authLock.Release();
            }
        }

        /// <summary>
        /// Yerel .rfbak yedek dosyasını Google Drive'daki Remofix_Backups klasörüne yükler.
        /// </summary>
        public static async Task<bool> UploadBackupFileAsync(string localFilePath)
        {
            Interlocked.Increment(ref _activeUploadCount);
            try
            {
                if (!File.Exists(localFilePath)) return false;

                var pkg = EmbeddedStorageService.LoadPackage();
                if (!pkg.GoogleDriveAutoUpload) return false;

                if (!HasStoredCredentials()) return false;

                var service = await GetDriveServiceAsync(allowPrompt: false);
                if (service == null) return false;

                string folderId = await GetOrCreateFolderIdAsync(service);
                string fileName = Path.GetFileName(localFilePath);
                string escapedName = EscapeDriveQueryValue(fileName);

                var listReq = service.Files.List();
                listReq.Q = $"'{EscapeDriveQueryValue(folderId)}' in parents and name = '{escapedName}' and trashed = false";
                listReq.Fields = "files(id, name)";
                var listRes = await listReq.ExecuteAsync();
                var existingFile = listRes.Files?.FirstOrDefault();

                await using var fileStream = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

                if (existingFile != null)
                {
                    var updateReq = service.Files.Update(
                        new Google.Apis.Drive.v3.Data.File(),
                        existingFile.Id,
                        fileStream,
                        "application/octet-stream");
                    var progress = await updateReq.UploadAsync();
                    if (progress.Status != Google.Apis.Upload.UploadStatus.Completed)
                    {
                        LastUploadError = progress.Exception?.Message ?? "Yükleme tamamlanamadı.";
                        UploadFailed?.Invoke(LastUploadError);
                        return false;
                    }
                    LastUploadError = null;
                    return true;
                }
                else
                {
                    var newFileMeta = new Google.Apis.Drive.v3.Data.File
                    {
                        Name = fileName,
                        Parents = new List<string> { folderId },
                        Description = "Remofix AES-256 Şifreli Kasa Yedeği"
                    };
                    var createReq = service.Files.Create(
                        newFileMeta,
                        fileStream,
                        "application/octet-stream");
                    var progress = await createReq.UploadAsync();
                    if (progress.Status != Google.Apis.Upload.UploadStatus.Completed)
                    {
                        LastUploadError = progress.Exception?.Message ?? "Yükleme tamamlanamadı.";
                        UploadFailed?.Invoke(LastUploadError);
                        return false;
                    }
                    LastUploadError = null;
                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Drive Upload Error: {ex.Message}");
                LastUploadError = ex.Message;
                UploadFailed?.Invoke(ex.Message);
                return false;
            }
            finally
            {
                Interlocked.Decrement(ref _activeUploadCount);
            }
        }

        public static async Task WaitForPendingUploadsAsync(TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (Volatile.Read(ref _activeUploadCount) > 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(100).ConfigureAwait(false);
            }
        }

        public static async Task<List<DriveCloudBackupItem>> ListCloudBackupsAsync()
        {
            var result = new List<DriveCloudBackupItem>();
            try
            {
                if (!HasStoredCredentials()) return result;

                var service = await GetDriveServiceAsync(allowPrompt: false);
                if (service == null) return result;

                string folderId = await GetOrCreateFolderIdAsync(service);

                var listReq = service.Files.List();
                listReq.Q = $"'{EscapeDriveQueryValue(folderId)}' in parents and trashed = false and name contains '.rfbak'";
                listReq.Fields = "files(id, name, size, createdTime)";
                listReq.OrderBy = "createdTime desc";
                listReq.PageSize = 50;

                var response = await listReq.ExecuteAsync();
                if (response.Files != null)
                {
                    foreach (var f in response.Files)
                    {
                        result.Add(new DriveCloudBackupItem
                        {
                            Id = f.Id,
                            Name = f.Name,
                            Size = f.Size,
                            CreatedTime = f.CreatedTimeDateTimeOffset?.DateTime
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Drive List Error: {ex.Message}");
            }
            return result;
        }

        public static async Task<bool> DownloadCloudBackupAsync(string fileId, string targetLocalPath)
        {
            try
            {
                var service = await GetDriveServiceAsync(allowPrompt: false);
                if (service == null) return false;

                var getReq = service.Files.Get(fileId);
                await using var fs = new FileStream(targetLocalPath, FileMode.Create, FileAccess.Write, FileShare.None);
                var progress = await getReq.DownloadAsync(fs);
                return progress.Status == Google.Apis.Download.DownloadStatus.Completed;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Drive Download Error: {ex.Message}");
                return false;
            }
        }

        private static async Task<DriveService?> GetDriveServiceAsync(bool allowPrompt = true)
        {
            if (_cachedService != null) return _cachedService;
            if (!allowPrompt && !HasStoredCredentials()) return null;

            var secrets = LoadClientSecrets();
            if (secrets == null) return null;

            await _authLock.WaitAsync();
            try
            {
                if (_cachedService != null) return _cachedService;

                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                var credential = await GoogleWebAuthorizationBroker.AuthorizeAsync(
                    secrets,
                    Scopes,
                    "user",
                    timeoutCts.Token,
                    new ProtectedFileDataStore(AuthTokenDir)
                );

                if (credential == null) return null;

                _cachedService = new DriveService(new BaseClientService.Initializer
                {
                    HttpClientInitializer = credential,
                    ApplicationName = ApplicationName
                });

                return _cachedService;
            }
            catch
            {
                return null;
            }
            finally
            {
                _authLock.Release();
            }
        }

        private static async Task<string> GetOrCreateFolderIdAsync(DriveService service)
        {
            if (!string.IsNullOrEmpty(_cachedFolderId))
            {
                return _cachedFolderId;
            }

            await _folderLock.WaitAsync();
            try
            {
                if (!string.IsNullOrEmpty(_cachedFolderId))
                {
                    return _cachedFolderId;
                }

                var listReq = service.Files.List();
                listReq.Q = $"mimeType = 'application/vnd.google-apps.folder' and name = '{EscapeDriveQueryValue(FolderName)}' and trashed = false";
                listReq.Fields = "files(id, name)";
                var res = await listReq.ExecuteAsync();

                var folder = res.Files?.FirstOrDefault();
                if (folder != null)
                {
                    _cachedFolderId = folder.Id;
                    return _cachedFolderId;
                }

                var newFolder = new Google.Apis.Drive.v3.Data.File
                {
                    Name = FolderName,
                    MimeType = "application/vnd.google-apps.folder",
                    Description = "Remofix Akıllı IMEI Kasası Güvenli Yedekleri"
                };

                var createReq = service.Files.Create(newFolder);
                createReq.Fields = "id";
                var created = await createReq.ExecuteAsync();
                _cachedFolderId = created.Id;
                return _cachedFolderId;
            }
            finally
            {
                _folderLock.Release();
            }
        }

        private static string EscapeDriveQueryValue(string value)
        {
            return (value ?? string.Empty).Replace("\\", "\\\\").Replace("'", "\\'");
        }
    }
}
