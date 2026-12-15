using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ImeiStudio.Services
{
    public class EngineProcessManager
    {
        private static Process? _engineProcess;
        private static readonly HttpClient _client = new() { Timeout = TimeSpan.FromSeconds(3) };
        private static readonly SemaphoreSlim _startLock = new(1, 1);

        public static string SessionApiToken { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        public static int EnginePort { get; private set; } = 0;
        public static string EngineBaseUrl => $"http://127.0.0.1:{EnginePort}";

        private static int AllocateFreeLocalPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        public static HttpRequestMessage CreateAuthorizedRequest(string relativePath)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, EngineBaseUrl + relativePath);
            req.Headers.Add("X-Remofix-Token", SessionApiToken);
            return req;
        }

        public static async Task EnsureEngineRunningAsync()
        {
            if (_engineProcess != null && !_engineProcess.HasExited && EnginePort > 0 && await IsEngineHealthyAsync())
            {
                return;
            }

            await _startLock.WaitAsync();
            try
            {
                if (_engineProcess != null && !_engineProcess.HasExited && EnginePort > 0 && await IsEngineHealthyAsync())
                {
                    return;
                }

                // Eski süreç kaldıysa temizle
                StopEngine();

                string? pythonScript = GetEmbeddedEngineScript();
                string? pythonExe = FindPythonExecutable();

                if (!string.IsNullOrEmpty(pythonScript) && !string.IsNullOrEmpty(pythonExe))
                {
                    EnginePort = AllocateFreeLocalPort();

                    var psi = new ProcessStartInfo
                    {
                        FileName = pythonExe,
                        Arguments = "-X utf8 -",
                        UseShellExecute = false,
                        RedirectStandardInput = true,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };
                    psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
                    psi.EnvironmentVariables["REMOFIX_API_TOKEN"] = SessionApiToken;
                    psi.EnvironmentVariables["REMOFIX_ENGINE_PORT"] = EnginePort.ToString();

                    _engineProcess = Process.Start(psi);
                    if (_engineProcess != null)
                    {
                        using (var writer = new StreamWriter(_engineProcess.StandardInput.BaseStream, new UTF8Encoding(false)))
                        {
                            writer.Write(pythonScript);
                            writer.Flush();
                        }
                        _engineProcess.StandardInput.Close();

                        for (int i = 0; i < 25; i++)
                        {
                            if (_engineProcess.HasExited) break;
                            await Task.Delay(400);
                            if (await IsEngineHealthyAsync())
                            {
                                return;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"EngineProcessManager Start Error: {ex.Message}");
            }
            finally
            {
                _startLock.Release();
            }
        }

        private static string? FindPythonExecutable()
        {
            var candidates = new List<string>();

            // 1. Bilinen kullanıcı/sistem Python kurulum dizinleri
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

            foreach (string root in new[] { Path.Combine(localAppData, "Programs", "Python"), programFiles })
            {
                try
                {
                    if (Directory.Exists(root))
                    {
                        foreach (string dir in Directory.GetDirectories(root, "Python*").OrderByDescending(d => d))
                        {
                            candidates.Add(Path.Combine(dir, "python.exe"));
                        }
                    }
                }
                catch { }
            }

            // 2. PATH üzerindeki dizinler (çalışma dizini '.' ve uygulama klasörü hariç)
            string baseDir = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
            string currentDir = Path.GetFullPath(Environment.CurrentDirectory).TrimEnd(Path.DirectorySeparatorChar);
            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(pathEnv))
            {
                foreach (string entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmed = entry.Trim().Trim('"');
                    if (string.IsNullOrEmpty(trimmed) || trimmed == ".") continue;
                    try
                    {
                        string fullDir = Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar);
                        if (string.Equals(fullDir, baseDir, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(fullDir, currentDir, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        candidates.Add(Path.Combine(fullDir, "python.exe"));
                    }
                    catch { }
                }
            }

            foreach (string exe in candidates)
            {
                try
                {
                    if (File.Exists(exe)) return exe;
                }
                catch { }
            }

            return null;
        }

        private static string? GetEmbeddedEngineScript()
        {
            try
            {
                var assembly = typeof(EngineProcessManager).Assembly;
                string? resName = Enumerable.FirstOrDefault(
                    assembly.GetManifestResourceNames(),
                    n => n.EndsWith("server_engine.py", StringComparison.OrdinalIgnoreCase));

                if (!string.IsNullOrEmpty(resName))
                {
                    using var stream = assembly.GetManifestResourceStream(resName);
                    if (stream != null)
                    {
                        using var reader = new StreamReader(stream, Encoding.UTF8);
                        return reader.ReadToEnd();
                    }
                }
            }
            catch { }

            try
            {
                string devPath = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\..\..\Engine\server_engine.py"));
                if (File.Exists(devPath))
                {
                    return File.ReadAllText(devPath, Encoding.UTF8);
                }
            }
            catch { }

            return null;
        }

        public static async Task<bool> IsEngineHealthyAsync()
        {
            if (EnginePort <= 0) return false;
            try
            {
                using var req = CreateAuthorizedRequest("/api/health");
                var res = await _client.SendAsync(req);
                return res.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }

        public static void StopEngine()
        {
            try
            {
                if (_engineProcess != null)
                {
                    if (!_engineProcess.HasExited)
                    {
                        _engineProcess.Kill(true);
                    }
                    _engineProcess.Dispose();
                    _engineProcess = null;
                }
            }
            catch { }
        }
    }
}
