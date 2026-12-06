using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace scarpa_connection_manager_win.Services
{
    public sealed class LocalWebServer : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly string _baseFolder;
        private readonly int _port;
        private int _stopped;

        public string BaseUrl => $"http://127.0.0.1:{_port}/";

        public LocalWebServer(string baseFolder)
        {
            if (string.IsNullOrWhiteSpace(baseFolder))
                throw new ArgumentException("Base folder is required.", nameof(baseFolder));

            _baseFolder = Path.GetFullPath(baseFolder)
                              .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                          + Path.DirectorySeparatorChar;

            _listener = new HttpListener();
            _port = BindAvailablePort(_listener);
        }

        public void Start()
        {
            if (Volatile.Read(ref _stopped) != 0)
                throw new ObjectDisposedException(nameof(LocalWebServer));

            if (!_listener.IsListening)
                _listener.Start();

            _ = Task.Run(HandleRequestsAsync);
        }

        public void Stop()
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0)
                return;

            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
        }

        public void Dispose() => Stop();

        private async Task HandleRequestsAsync()
        {
            while (Volatile.Read(ref _stopped) == 0)
            {
                HttpListenerContext context;
                try
                {
                    if (!_listener.IsListening) break;
                    context = await _listener.GetContextAsync();
                }
                catch (HttpListenerException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (InvalidOperationException) { break; }

                _ = Task.Run(() => ProcessRequest(context));
            }
        }

        private void ProcessRequest(HttpListenerContext context)
        {
            try
            {
                string rawPath = context.Request.Url?.AbsolutePath ?? "/";
                string decodedPath = Uri.UnescapeDataString(rawPath).TrimStart('/');

                if (string.IsNullOrWhiteSpace(decodedPath))
                    decodedPath = "UserGuide.html";

                string relativePath = decodedPath.Replace('/', Path.DirectorySeparatorChar);
                string fullPath = Path.GetFullPath(Path.Combine(_baseFolder, relativePath));

                // Block any path escaping _baseFolder
                if (!fullPath.StartsWith(_baseFolder, StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = 403;
                    return;
                }

                if (File.Exists(fullPath))
                {
                    byte[] buffer = File.ReadAllBytes(fullPath);
                    string ext = Path.GetExtension(fullPath).ToLowerInvariant();

                    context.Response.StatusCode = 200;
                    context.Response.ContentType = ext switch
                    {
                        ".html" or ".htm" => "text/html; charset=utf-8",
                        ".css" => "text/css; charset=utf-8",
                        ".js" => "application/javascript; charset=utf-8",
                        ".json" => "application/json; charset=utf-8",
                        ".png" => "image/png",
                        ".jpg" or ".jpeg" => "image/jpeg",
                        ".gif" => "image/gif",
                        ".webp" => "image/webp",
                        ".svg" => "image/svg+xml",
                        ".ico" => "image/x-icon",
                        ".woff" => "font/woff",
                        ".woff2" => "font/woff2",
                        _ => "application/octet-stream"
                    };
                    context.Response.ContentLength64 = buffer.Length;
                    context.Response.OutputStream.Write(buffer, 0, buffer.Length);
                }
                else
                {
                    context.Response.StatusCode = 404;
                }
            }
            catch
            {
                try { context.Response.StatusCode = 500; } catch { }
            }
            finally
            {
                try { context.Response.OutputStream.Close(); } catch { }
            }
        }

        private static int BindAvailablePort(HttpListener listener)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                int port = GetAvailablePort();
                string prefix = $"http://127.0.0.1:{port}/";
                listener.Prefixes.Clear();
                listener.Prefixes.Add(prefix);

                try
                {
                    listener.Start();
                    return port;
                }
                catch (HttpListenerException) when (attempt < 4)
                {
                    // Port was claimed between probe and bind; retry with a fresh ephemeral port
                }
            }

            throw new InvalidOperationException("Could not bind LocalWebServer to a free loopback port.");
        }

        private static int GetAvailablePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            try
            {
                probe.Start();
                return ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            finally
            {
                try { probe.Stop(); } catch { }
            }
        }
    }
}