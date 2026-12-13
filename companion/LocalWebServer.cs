using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MobKeyCompanion
{
    public sealed class LocalWebServer : IDisposable
    {
        private const string WsGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        private const int MaxHeaderBytes = 32 * 1024;
        private const int MaxWsPayloadBytes = 1024 * 1024;

        private readonly int _requestedHttpsPort;
        private readonly int _requestedHttpPort;
        private readonly string _caCrtPath;
        private readonly SecurityManager _security;
        private readonly Action<byte[]> _packetDispatcher;

        private readonly object _certLock = new object();
        private X509Certificate2 _serverCert;
        private readonly Dictionary<string, byte[]> _embeddedAssets;

        private TcpListener _httpsListener;
        private TcpListener _httpListener;
        private readonly ConcurrentDictionary<string, WebSocketSession> _wsSessions =
            new ConcurrentDictionary<string, WebSocketSession>(StringComparer.Ordinal);
        private long _nextClientSeq;
        private volatile bool _running;
        private volatile bool _disposed;

        public int BoundHttpsPort { get; private set; }
        public int BoundHttpPort { get; private set; }
        public bool IsRunning { get { return _running; } }

        public event Action ClientsChanged;
        public event Action AuthenticatedClientDisconnected;
        public event Action<string> ServerError;

        public LocalWebServer(
            int httpsPort,
            int httpPort,
            string caCrtPath,
            X509Certificate2 initialCert,
            SecurityManager security,
            Action<byte[]> packetDispatcher = null)
        {
            _requestedHttpsPort = httpsPort;
            _requestedHttpPort = httpPort;
            _caCrtPath = caCrtPath;
            _serverCert = initialCert;
            _security = security;
            _packetDispatcher = packetDispatcher ?? InputInjector.ExecutePacket;
            _embeddedAssets = LoadEmbeddedWebAssets();
        }

        public static Dictionary<string, byte[]> LoadEmbeddedWebAssets()
        {
            var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            Assembly asm = Assembly.GetExecutingAssembly();
            foreach (string resName in asm.GetManifestResourceNames())
            {
                if (!resName.StartsWith("web/", StringComparison.OrdinalIgnoreCase)) continue;
                using (Stream s = asm.GetManifestResourceStream(resName))
                {
                    if (s == null) continue;
                    using (var ms = new MemoryStream())
                    {
                        s.CopyTo(ms);
                        map[resName.Replace('\\', '/')] = ms.ToArray();
                    }
                }
            }
            return map;
        }

        public void Start()
        {
            if (_disposed || _running) return;
            try
            {
                _httpsListener = new TcpListener(IPAddress.Any, _requestedHttpsPort);
                _httpsListener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _httpsListener.Start(128);
                BoundHttpsPort = ((IPEndPoint)_httpsListener.LocalEndpoint).Port;

                _httpListener = new TcpListener(IPAddress.Any, _requestedHttpPort);
                _httpListener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _httpListener.Start(64);
                BoundHttpPort = ((IPEndPoint)_httpListener.LocalEndpoint).Port;

                _running = true;

                Task.Run(() => AcceptLoopAsync(_httpsListener, true));
                Task.Run(() => AcceptLoopAsync(_httpListener, false));
            }
            catch (Exception ex)
            {
                Stop();
                var err = ServerError;
                if (err != null) err(ex.Message);
            }
        }

        public void ReloadCertificate(X509Certificate2 newCert)
        {
            if (newCert == null) return;
            X509Certificate2 old;
            lock (_certLock)
            {
                old = _serverCert;
                _serverCert = newCert;
            }
            if (old != null && !ReferenceEquals(old, newCert))
            {
                try { old.Dispose(); } catch { }
            }
        }

        public List<string> GetConnectedClientNames()
        {
            var list = new List<string>();
            foreach (var kv in _wsSessions)
            {
                var s = kv.Value;
                if (s.Authenticated)
                {
                    list.Add(string.Format("{0} ({1})", s.DeviceName, s.RemoteIp));
                }
            }
            return list;
        }

        public void KickAllClients()
        {
            foreach (var kv in _wsSessions)
            {
                kv.Value.KickAndClose();
            }
            _wsSessions.Clear();
            RaiseClientsChanged();
        }

        public void KickTrustedDevice(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return;
            bool kickedAny = false;
            foreach (var kv in _wsSessions)
            {
                if (string.Equals(kv.Value.TrustedDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                {
                    WebSocketSession removed;
                    _wsSessions.TryRemove(kv.Key, out removed);
                    kv.Value.KickAndClose();
                    kickedAny = true;
                }
            }
            if (kickedAny) RaiseClientsChanged();
        }

        private async Task AcceptLoopAsync(TcpListener listener, bool isHttps)
        {
            while (_running && listener != null)
            {
                TcpClient client = null;
                bool shouldDelay = false;
                try
                {
                    client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch
                {
                    if (!_running) break;
                    shouldDelay = true;
                }

                if (shouldDelay)
                {
                    await Task.Delay(50).ConfigureAwait(false);
                    continue;
                }

                if (client != null)
                {
                    var ignored = Task.Run(() => HandleClientAsync(client, isHttps));
                }
            }
        }

        private async Task HandleClientAsync(TcpClient tcpClient, bool isHttps)
        {
            Stream stream = null;
            try
            {
                tcpClient.NoDelay = true;
                tcpClient.ReceiveTimeout = 0;
                tcpClient.SendTimeout = 10000;
                try
                {
                    tcpClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                    byte[] keepAlive = new byte[12];
                    Buffer.BlockCopy(BitConverter.GetBytes((uint)1), 0, keepAlive, 0, 4);
                    Buffer.BlockCopy(BitConverter.GetBytes((uint)5000), 0, keepAlive, 4, 4);
                    Buffer.BlockCopy(BitConverter.GetBytes((uint)1500), 0, keepAlive, 8, 4);
                    tcpClient.Client.IOControl(IOControlCode.KeepAliveValues, keepAlive, null);
                }
                catch { }

                string remoteIp = "unknown";
                string localIp = "127.0.0.1";
                try
                {
                    var ep = tcpClient.Client.RemoteEndPoint as IPEndPoint;
                    if (ep != null) remoteIp = NormalizeIp(ep.Address.ToString());
                    var lep = tcpClient.Client.LocalEndPoint as IPEndPoint;
                    if (lep != null) localIp = NormalizeIp(lep.Address.ToString());
                }
                catch { }

                NetworkStream netStream = tcpClient.GetStream();
                if (isHttps)
                {
                    X509Certificate2 cert;
                    lock (_certLock)
                    {
                        cert = _serverCert;
                    }
                    if (cert == null)
                    {
                        tcpClient.Close();
                        return;
                    }
                    var ssl = new System.Net.Security.SslStream(netStream, false);
                    await ssl.AuthenticateAsServerAsync(cert, false, SslProtocols.Tls12, false).ConfigureAwait(false);
                    stream = ssl;
                }
                else
                {
                    stream = netStream;
                }

                var reader = new StreamBuffer(stream);
                while (_running)
                {
                    HttpRequest req = await ReadHttpRequestAsync(reader).ConfigureAwait(false);
                    if (req == null) break;

                    if (req.Malformed)
                    {
                        await WriteTextResponseAsync(stream, "HTTP/1.1", 400, "Bad Request", "Bad Request", false, null).ConfigureAwait(false);
                        break;
                    }

                    if (!isHttps)
                    {
                        if (req.IsWebSocketUpgrade)
                        {
                            await WriteTextResponseAsync(stream, "HTTP/1.1", 403, "Forbidden", "Forbidden", false, null).ConfigureAwait(false);
                            break;
                        }
                        if (req.Method != "GET" && req.Method != "HEAD")
                        {
                            await WriteTextResponseAsync(stream, "HTTP/1.1", 405, "Method Not Allowed", "Method Not Allowed", req.Method == "HEAD",
                                new[] { "Allow: GET, HEAD" }).ConfigureAwait(false);
                            if (!req.KeepAlive) break;
                            continue;
                        }

                        await HandleSetupHttpRequestAsync(stream, req).ConfigureAwait(false);
                        if (!req.KeepAlive) break;
                        continue;
                    }

                    // HTTPS (:8443)
                    if (req.IsWebSocketUpgrade)
                    {
                        if (req.Path != "/" && req.Path != "/ws")
                        {
                            await WriteTextResponseAsync(stream, "HTTP/1.1", 404, "Not Found", "Not Found", false, null).ConfigureAwait(false);
                            break;
                        }

                        string wsKey;
                        if (!req.Headers.TryGetValue("sec-websocket-key", out wsKey) || string.IsNullOrWhiteSpace(wsKey))
                        {
                            await WriteTextResponseAsync(stream, "HTTP/1.1", 400, "Bad Request", "Missing Sec-WebSocket-Key", false, null).ConfigureAwait(false);
                            break;
                        }

                        string acceptKey = ComputeWsAcceptKey(wsKey.Trim());
                        string upgradeResp =
                            "HTTP/1.1 101 Switching Protocols\r\n" +
                            "Upgrade: websocket\r\n" +
                            "Connection: Upgrade\r\n" +
                            "Sec-WebSocket-Accept: " + acceptKey + "\r\n\r\n";
                        byte[] upgradeBytes = Encoding.ASCII.GetBytes(upgradeResp);
                        await stream.WriteAsync(upgradeBytes, 0, upgradeBytes.Length).ConfigureAwait(false);
                        await stream.FlushAsync().ConfigureAwait(false);

                        await RunWebSocketSessionAsync(stream, reader, remoteIp, ClassifyTransport(localIp)).ConfigureAwait(false);
                        return;
                    }

                    if (req.Method != "GET" && req.Method != "HEAD")
                    {
                        await WriteTextResponseAsync(stream, "HTTP/1.1", 405, "Method Not Allowed", "Method Not Allowed", req.Method == "HEAD",
                            new[] { "Allow: GET, HEAD" }).ConfigureAwait(false);
                        if (!req.KeepAlive) break;
                        continue;
                    }

                    await HandleHttpsStaticRequestAsync(stream, req).ConfigureAwait(false);
                    if (!req.KeepAlive) break;
                }
            }
            catch
            {
            }
            finally
            {
                if (stream != null)
                {
                    try { stream.Dispose(); } catch { }
                }
                try { tcpClient.Close(); } catch { }
            }
        }

        private async Task HandleSetupHttpRequestAsync(Stream stream, HttpRequest req)
        {
            bool headOnly = req.Method == "HEAD";
            if (req.Path == "/" || req.Path == "/setup")
            {
                byte[] htmlBytes;
                if (_embeddedAssets.TryGetValue("web/setup.html", out htmlBytes))
                {
                    await WriteBytesResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", htmlBytes, headOnly,
                        new[] { "Cache-Control: no-cache" }).ConfigureAwait(false);
                }
                else
                {
                    await WriteTextResponseAsync(stream, "HTTP/1.1", 404, "Not Found", "Not Found", headOnly, null).ConfigureAwait(false);
                }
                return;
            }

            if (req.Path == "/ca.crt")
            {
                if (!string.IsNullOrEmpty(_caCrtPath) && File.Exists(_caCrtPath))
                {
                    byte[] caBytes = File.ReadAllBytes(_caCrtPath);
                    await WriteBytesResponseAsync(stream, 200, "OK", "application/x-x509-ca-cert", caBytes, headOnly,
                        new[]
                        {
                            "Content-Disposition: attachment; filename=\"mobkey-ca.crt\"",
                            "Cache-Control: no-cache"
                        }).ConfigureAwait(false);
                }
                else
                {
                    await WriteTextResponseAsync(stream, "HTTP/1.1", 404, "Not Found", "CA certificate not found", headOnly, null).ConfigureAwait(false);
                }
                return;
            }

            if (req.Path == "/api/info")
            {
                string json = CertManager.BuildNetworkInfoJson(BoundHttpsPort, BoundHttpPort);
                byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
                await WriteBytesResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", jsonBytes, headOnly,
                    new[] { "Cache-Control: no-store" }).ConfigureAwait(false);
                return;
            }

            await WriteTextResponseAsync(stream, "HTTP/1.1", 404, "Not Found", "Not Found", headOnly, null).ConfigureAwait(false);
        }

        private async Task HandleHttpsStaticRequestAsync(Stream stream, HttpRequest req)
        {
            bool headOnly = req.Method == "HEAD";
            if (req.Path == "/api/info")
            {
                string json = CertManager.BuildNetworkInfoJson(BoundHttpsPort, BoundHttpPort);
                byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
                await WriteBytesResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", jsonBytes, headOnly,
                    new[] { "Cache-Control: no-store" }).ConfigureAwait(false);
                return;
            }

            string resKey = ResolveEmbeddedAssetKey(req.Path);
            byte[] assetBytes;
            if (resKey != null && _embeddedAssets.TryGetValue(resKey, out assetBytes))
            {
                string mime = GetMimeType(resKey);
                string[] extra = resKey.Equals("web/sw.js", StringComparison.OrdinalIgnoreCase)
                    ? new[] { "Cache-Control: no-cache", "Service-Worker-Allowed: /" }
                    : new[] { "Cache-Control: no-cache" };
                await WriteBytesResponseAsync(stream, 200, "OK", mime, assetBytes, headOnly, extra).ConfigureAwait(false);
                return;
            }

            await WriteTextResponseAsync(stream, "HTTP/1.1", 404, "Not Found", "Not Found", headOnly, null).ConfigureAwait(false);
        }

        private async Task RunWebSocketSessionAsync(Stream stream, StreamBuffer reader, string remoteIp, string transportLabel)
        {
            string wsId = "ws" + Interlocked.Increment(ref _nextClientSeq);
            var session = new WebSocketSession(wsId, remoteIp, transportLabel, stream, reader, _security, _packetDispatcher, () => RaiseClientsChanged());
            _wsSessions[wsId] = session;

            try
            {
                await session.RunAsync().ConfigureAwait(false);
            }
            finally
            {
                WebSocketSession removed;
                bool had = _wsSessions.TryRemove(wsId, out removed);
                bool wasAuthed = session.Authenticated;
                session.Dispose();
                if (had && wasAuthed)
                {
                    InputInjector.ReleaseAllHeldInputs();
                    RaiseClientsChanged();
                    var disc = AuthenticatedClientDisconnected;
                    if (disc != null) disc();
                }
            }
        }

        private static string ClassifyTransport(string localIp)
        {
            try
            {
                foreach (var ep in CertManager.GetLocalEndpoints())
                {
                    if (string.Equals(ep.IpAddress, localIp, StringComparison.Ordinal))
                    {
                        if (ep.IsBluetoothPan) return "BT PAN";
                        if (ep.IsWifi) return "Wi-Fi";
                        return "LAN";
                    }
                }
            }
            catch { }
            return "Wi-Fi";
        }

        private void RaiseClientsChanged()
        {
            var h = ClientsChanged;
            if (h != null) h();
        }

        private static string ResolveEmbeddedAssetKey(string urlPath)
        {
            if (string.IsNullOrEmpty(urlPath) || urlPath.IndexOf('\0') >= 0) return null;
            string decoded;
            try
            {
                decoded = Uri.UnescapeDataString(urlPath);
            }
            catch
            {
                return null;
            }
            if (decoded.IndexOf('\0') >= 0 || decoded.Contains("..")) return null;
            string rel = decoded == "/" ? "index.html" : decoded.TrimStart('/');
            if (string.IsNullOrEmpty(rel)) return null;
            rel = rel.Replace('\\', '/');
            if (rel.StartsWith("/", StringComparison.Ordinal) || rel.Contains("//")) return null;
            return "web/" + rel;
        }

        private static string GetMimeType(string resPath)
        {
            string ext = Path.GetExtension(resPath).ToLowerInvariant();
            switch (ext)
            {
                case ".html": return "text/html; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".js":
                case ".mjs": return "application/javascript; charset=utf-8";
                case ".webmanifest": return "application/manifest+json; charset=utf-8";
                case ".json": return "application/json; charset=utf-8";
                case ".svg": return "image/svg+xml";
                case ".png": return "image/png";
                case ".ico": return "image/x-icon";
                case ".txt": return "text/plain; charset=utf-8";
                case ".crt": return "application/x-x509-ca-cert";
                default: return "application/octet-stream";
            }
        }

        private static string ComputeWsAcceptKey(string clientKey)
        {
            using (SHA1 sha1 = SHA1.Create())
            {
                byte[] hash = sha1.ComputeHash(Encoding.ASCII.GetBytes(clientKey + WsGuid));
                return Convert.ToBase64String(hash);
            }
        }

        private static string NormalizeIp(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return "unknown";
            if (ip.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase))
            {
                return ip.Substring(7);
            }
            return ip;
        }

        private static async Task<HttpRequest> ReadHttpRequestAsync(StreamBuffer reader)
        {
            byte[] headerBytes = await reader.ReadUntilHeaderEndAsync(MaxHeaderBytes).ConfigureAwait(false);
            if (headerBytes == null || headerBytes.Length == 0) return null;

            string raw = Encoding.ASCII.GetString(headerBytes);
            string[] lines = raw.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0) return new HttpRequest { Malformed = true };

            string[] reqLine = lines[0].Split(' ');
            if (reqLine.Length < 3) return new HttpRequest { Malformed = true };

            string method = reqLine[0].Trim().ToUpperInvariant();
            string target = reqLine[1].Trim();
            string version = reqLine[2].Trim().ToUpperInvariant();
            int qIdx = target.IndexOf('?');
            string path = qIdx >= 0 ? target.Substring(0, qIdx) : target;
            if (string.IsNullOrEmpty(path)) path = "/";

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrEmpty(line)) break;
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                string name = line.Substring(0, colon).Trim();
                string val = line.Substring(colon + 1).Trim();
                headers[name] = val;
            }

            string connHeader;
            headers.TryGetValue("connection", out connHeader);
            string upgHeader;
            headers.TryGetValue("upgrade", out upgHeader);

            bool keepAlive = version == "HTTP/1.1";
            if (!string.IsNullOrEmpty(connHeader))
            {
                if (connHeader.IndexOf("close", StringComparison.OrdinalIgnoreCase) >= 0) keepAlive = false;
                else if (connHeader.IndexOf("keep-alive", StringComparison.OrdinalIgnoreCase) >= 0) keepAlive = true;
            }

            bool isWsUpgrade =
                !string.IsNullOrEmpty(upgHeader) &&
                upgHeader.IndexOf("websocket", StringComparison.OrdinalIgnoreCase) >= 0 &&
                !string.IsNullOrEmpty(connHeader) &&
                connHeader.IndexOf("upgrade", StringComparison.OrdinalIgnoreCase) >= 0;

            return new HttpRequest
            {
                Method = method,
                Path = path,
                Headers = headers,
                KeepAlive = keepAlive,
                IsWebSocketUpgrade = isWsUpgrade
            };
        }

        private static Task WriteTextResponseAsync(
            Stream stream,
            string httpVer,
            int statusCode,
            string reason,
            string text,
            bool headOnly,
            string[] extraHeaders)
        {
            byte[] body = Encoding.UTF8.GetBytes(text ?? string.Empty);
            return WriteBytesResponseAsync(stream, statusCode, reason, "text/plain; charset=utf-8", body, headOnly, extraHeaders);
        }

        private static async Task WriteBytesResponseAsync(
            Stream stream,
            int statusCode,
            string reason,
            string contentType,
            byte[] body,
            bool headOnly,
            string[] extraHeaders)
        {
            var sb = new StringBuilder();
            sb.AppendFormat("HTTP/1.1 {0} {1}\r\n", statusCode, reason);
            sb.AppendFormat("Content-Type: {0}\r\n", contentType);
            sb.AppendFormat("Content-Length: {0}\r\n", body.Length);
            sb.Append("X-Content-Type-Options: nosniff\r\n");
            if (extraHeaders != null)
            {
                foreach (string h in extraHeaders)
                {
                    if (!string.IsNullOrEmpty(h)) sb.Append(h).Append("\r\n");
                }
            }
            sb.Append("\r\n");

            byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
            await stream.WriteAsync(headerBytes, 0, headerBytes.Length).ConfigureAwait(false);
            if (!headOnly && body.Length > 0)
            {
                await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
            }
            await stream.FlushAsync().ConfigureAwait(false);
        }

        public void Stop()
        {
            _running = false;
            KickAllClients();
            try { if (_httpsListener != null) _httpsListener.Stop(); } catch { }
            try { if (_httpListener != null) _httpListener.Stop(); } catch { }
            _httpsListener = null;
            _httpListener = null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            lock (_certLock)
            {
                if (_serverCert != null)
                {
                    try { _serverCert.Dispose(); } catch { }
                    _serverCert = null;
                }
            }
        }

        private sealed class HttpRequest
        {
            public string Method;
            public string Path;
            public Dictionary<string, string> Headers;
            public bool KeepAlive;
            public bool IsWebSocketUpgrade;
            public bool Malformed;
        }

        private sealed class StreamBuffer
        {
            private readonly Stream _stream;
            private readonly byte[] _buf = new byte[16384];
            private int _pos;
            private int _len;

            public StreamBuffer(Stream stream)
            {
                _stream = stream;
            }

            public async Task<byte[]> ReadUntilHeaderEndAsync(int maxBytes)
            {
                using (var ms = new MemoryStream())
                {
                    int state = 0; // matches \r\n\r\n
                    while (true)
                    {
                        if (_pos >= _len)
                        {
                            _pos = 0;
                            _len = await _stream.ReadAsync(_buf, 0, _buf.Length).ConfigureAwait(false);
                            if (_len == 0)
                            {
                                return ms.Length == 0 ? null : ms.ToArray();
                            }
                        }

                        while (_pos < _len)
                        {
                            byte b = _buf[_pos++];
                            ms.WriteByte(b);
                            if (ms.Length > maxBytes) return null;

                            if (state == 0 && b == '\r') state = 1;
                            else if (state == 1 && b == '\n') state = 2;
                            else if (state == 2 && b == '\r') state = 3;
                            else if (state == 3 && b == '\n') return ms.ToArray();
                            else state = (b == '\r') ? 1 : 0;
                        }
                    }
                }
            }

            public async Task<byte[]> ReadExactAsync(int count)
            {
                if (count == 0) return new byte[0];
                byte[] res = new byte[count];
                int offset = 0;
                while (offset < count)
                {
                    if (_pos < _len)
                    {
                        int avail = _len - _pos;
                        int take = Math.Min(avail, count - offset);
                        Buffer.BlockCopy(_buf, _pos, res, offset, take);
                        _pos += take;
                        offset += take;
                        continue;
                    }

                    _pos = 0;
                    _len = await _stream.ReadAsync(_buf, 0, _buf.Length).ConfigureAwait(false);
                    if (_len == 0) return null;
                }
                return res;
            }
        }

        private sealed class WebSocketSession : IDisposable
        {
            private readonly string _id;
            private readonly Stream _stream;
            private readonly StreamBuffer _reader;
            private readonly SecurityManager _security;
            private readonly Action<byte[]> _packetDispatcher;
            private readonly Action _onAuthChanged;
            private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
            private volatile bool _closed;

            public string RemoteIp { get; private set; }
            public string TransportLabel { get; private set; }
            public string DeviceName { get; private set; }
            public string TrustedDeviceId { get; private set; }
            public bool Authenticated { get; private set; }
            public bool AuthenticatedWithPin { get; private set; }

            public WebSocketSession(
                string id,
                string remoteIp,
                string transportLabel,
                Stream stream,
                StreamBuffer reader,
                SecurityManager security,
                Action<byte[]> packetDispatcher,
                Action onAuthChanged)
            {
                _id = id;
                RemoteIp = remoteIp;
                TransportLabel = string.IsNullOrEmpty(transportLabel) ? "Wi-Fi" : transportLabel;
                DeviceName = "Phone";
                _stream = stream;
                _reader = reader;
                _security = security;
                _packetDispatcher = packetDispatcher;
                _onAuthChanged = onAuthChanged;
            }

            public async Task RunAsync()
            {
                // Always send NeedPin + serverId immediately on connect
                await SendFrameAsync(0x02, _security.BuildAuthStatusPacket(AuthStatus.NeedPin, 0x00)).ConfigureAwait(false);

                int fragOpcode = -1;
                MemoryStream fragStream = null;
                var pingCts = new CancellationTokenSource();
                var pingLoop = Task.Run(async () =>
                {
                    byte[] pingPayload = new byte[] { 0x4D, 0x4B };
                    while (!pingCts.IsCancellationRequested && !_closed)
                    {
                        try
                        {
                            await Task.Delay(8000, pingCts.Token).ConfigureAwait(false);
                            if (pingCts.IsCancellationRequested || _closed) break;
                            await SendFrameAsync(0x09, pingPayload).ConfigureAwait(false);
                        }
                        catch
                        {
                            break;
                        }
                    }
                });

                try
                {
                    while (!_closed)
                {
                    byte[] hdr = await _reader.ReadExactAsync(2).ConfigureAwait(false);
                    if (hdr == null) break;

                    bool fin = (hdr[0] & 0x80) != 0;
                    int rsv = hdr[0] & 0x70;
                    int opcode = hdr[0] & 0x0F;
                    bool masked = (hdr[1] & 0x80) != 0;
                    ulong payloadLen = (ulong)(hdr[1] & 0x7F);

                    if (rsv != 0 || !masked)
                    {
                        await SendCloseAsync(1002).ConfigureAwait(false);
                        break;
                    }

                    if (payloadLen == 126)
                    {
                        byte[] ext = await _reader.ReadExactAsync(2).ConfigureAwait(false);
                        if (ext == null) break;
                        payloadLen = (ulong)((ext[0] << 8) | ext[1]);
                    }
                    else if (payloadLen == 127)
                    {
                        byte[] ext = await _reader.ReadExactAsync(8).ConfigureAwait(false);
                        if (ext == null) break;
                        if ((ext[0] & 0x80) != 0)
                        {
                            await SendCloseAsync(1002).ConfigureAwait(false);
                            break;
                        }
                        payloadLen = 0;
                        for (int i = 0; i < 8; i++) payloadLen = (payloadLen << 8) | ext[i];
                    }

                    bool isControl = (opcode & 0x08) != 0;
                    if (isControl && (!fin || payloadLen > 125))
                    {
                        await SendCloseAsync(1002).ConfigureAwait(false);
                        break;
                    }

                    if (payloadLen > (ulong)MaxWsPayloadBytes)
                    {
                        await SendCloseAsync(1009).ConfigureAwait(false);
                        break;
                    }

                    byte[] maskKey = await _reader.ReadExactAsync(4).ConfigureAwait(false);
                    if (maskKey == null) break;

                    byte[] payload = await _reader.ReadExactAsync((int)payloadLen).ConfigureAwait(false);
                    if (payload == null) break;

                    for (int i = 0; i < payload.Length; i++)
                    {
                        payload[i] ^= maskKey[i & 3];
                    }

                    if (opcode == 0x08) // Close
                    {
                        ushort code = 1000;
                        if (payload.Length >= 2)
                        {
                            code = (ushort)((payload[0] << 8) | payload[1]);
                        }
                        await SendCloseAsync(code).ConfigureAwait(false);
                        break;
                    }
                    if (opcode == 0x09) // Ping
                    {
                        await SendFrameAsync(0x0A, payload).ConfigureAwait(false);
                        continue;
                    }
                    if (opcode == 0x0A) // Pong
                    {
                        continue;
                    }

                    if (opcode == 0x00) // Continuation
                    {
                        if (fragOpcode < 0 || fragStream == null)
                        {
                            await SendCloseAsync(1002).ConfigureAwait(false);
                            break;
                        }
                        if (fragStream.Length + payload.Length > MaxWsPayloadBytes)
                        {
                            await SendCloseAsync(1009).ConfigureAwait(false);
                            break;
                        }
                        fragStream.Write(payload, 0, payload.Length);
                        if (!fin) continue;

                        byte[] assembled = fragStream.ToArray();
                        int finalOp = fragOpcode;
                        fragStream.Dispose();
                        fragStream = null;
                        fragOpcode = -1;
                        if (finalOp == 0x02) await HandleBinaryMessageAsync(assembled).ConfigureAwait(false);
                        continue;
                    }

                    if (opcode != 0x01 && opcode != 0x02)
                    {
                        await SendCloseAsync(1002).ConfigureAwait(false);
                        break;
                    }

                    if (fragOpcode >= 0)
                    {
                        await SendCloseAsync(1002).ConfigureAwait(false);
                        break;
                    }

                    if (!fin)
                    {
                        fragOpcode = opcode;
                        fragStream = new MemoryStream(payload.Length);
                        fragStream.Write(payload, 0, payload.Length);
                        continue;
                    }

                    if (opcode == 0x02)
                    {
                        await HandleBinaryMessageAsync(payload).ConfigureAwait(false);
                    }
                    }
                }
                finally
                {
                    pingCts.Cancel();
                    pingCts.Dispose();
                    if (fragStream != null) fragStream.Dispose();
                }
            }

            private async Task HandleBinaryMessageAsync(byte[] data)
            {
                if (data == null || data.Length == 0) return;
                byte op = data[0];

                if (op == 0x11 && data.Length >= 5)
                {
                    byte[] pong = new byte[5];
                    pong[0] = 0x81;
                    Buffer.BlockCopy(data, 1, pong, 1, 4);
                    await SendFrameAsync(0x02, pong).ConfigureAwait(false);
                    return;
                }

                if (op == 0x10)
                {
                    string raw = Encoding.UTF8.GetString(data, 1, data.Length - 1);
                    int sep = raw.IndexOf('|');
                    string pin = sep >= 0 ? raw.Substring(0, sep) : raw;
                    string devName = SecurityManager.SanitizeDeviceName(sep >= 0 ? raw.Substring(sep + 1) : "Phone");

                    var res = _security.VerifyPin("ws:" + RemoteIp, pin);
                    Authenticated = res.Success;
                    AuthenticatedWithPin = res.Success;
                    TrustedDeviceId = null;
                    if (res.Success)
                    {
                        DeviceName = devName;
                    }
                    await SendFrameAsync(0x02, _security.BuildAuthStatusPacket(res.Status, res.Detail)).ConfigureAwait(false);
                    if (res.Success && _onAuthChanged != null)
                    {
                        _onAuthChanged();
                    }
                    return;
                }

                if (op == 0x12) // Token Auth: [0x12, ...16-byte token, ...optional utf8 deviceName]
                {
                    byte[] token = null;
                    string devName = null;
                    if (data.Length >= 1 + SecurityManager.TrustTokenByteLength)
                    {
                        token = new byte[SecurityManager.TrustTokenByteLength];
                        Buffer.BlockCopy(data, 1, token, 0, SecurityManager.TrustTokenByteLength);
                        int nameOffset = 1 + SecurityManager.TrustTokenByteLength;
                        if (data.Length > nameOffset)
                        {
                            string rawName = Encoding.UTF8.GetString(data, nameOffset, data.Length - nameOffset);
                            if (!string.IsNullOrWhiteSpace(rawName))
                            {
                                devName = SecurityManager.SanitizeDeviceName(rawName);
                            }
                        }
                    }

                    TrustedDeviceInfo matched;
                    var res = _security.VerifyTrustToken("ws:" + RemoteIp, token, devName, TransportLabel, RemoteIp, out matched);
                    Authenticated = res.Success;
                    AuthenticatedWithPin = false;
                    if (res.Success && matched != null)
                    {
                        TrustedDeviceId = matched.Id;
                        DeviceName = matched.Name;
                    }
                    else
                    {
                        TrustedDeviceId = null;
                    }
                    await SendFrameAsync(0x02, _security.BuildAuthStatusPacket(res.Status, res.Detail)).ConfigureAwait(false);
                    if (res.Success && _onAuthChanged != null)
                    {
                        _onAuthChanged();
                    }
                    return;
                }

                if (op == 0x13) // Issue Trust Token: [0x13, ...optional utf8 deviceName]
                {
                    if (!Authenticated)
                    {
                        await SendFrameAsync(0x02, _security.BuildAuthStatusPacket(AuthStatus.NeedPin, 0x00)).ConfigureAwait(false);
                        return;
                    }
                    if (!AuthenticatedWithPin || !string.IsNullOrEmpty(TrustedDeviceId))
                    {
                        return;
                    }

                    string reqName = DeviceName;
                    if (data.Length > 1)
                    {
                        string rawName = Encoding.UTF8.GetString(data, 1, data.Length - 1);
                        if (!string.IsNullOrWhiteSpace(rawName))
                        {
                            reqName = SecurityManager.SanitizeDeviceName(rawName);
                        }
                    }

                    TrustedDeviceInfo issued;
                    byte[] rawToken = _security.IssueTrustToken(reqName, TransportLabel, RemoteIp, out issued);
                    TrustedDeviceId = issued.Id;
                    DeviceName = issued.Name;

                    byte[] resp = new byte[1 + rawToken.Length];
                    resp[0] = 0x83;
                    Buffer.BlockCopy(rawToken, 0, resp, 1, rawToken.Length);
                    await SendFrameAsync(0x02, resp).ConfigureAwait(false);
                    if (_onAuthChanged != null) _onAuthChanged();
                    return;
                }

                if (op >= 0x01 && op <= 0x07)
                {
                    if (!Authenticated)
                    {
                        await SendFrameAsync(0x02, _security.BuildAuthStatusPacket(AuthStatus.NeedPin, 0x00)).ConfigureAwait(false);
                        return;
                    }
                    _packetDispatcher(data);
                }
            }

            public void KickAndClose()
            {
                if (_closed) return;
                Authenticated = false;
                Task.Run(async () =>
                {
                    try
                    {
                        await SendFrameAsync(0x02, new byte[] { 0x82, 0x01 }).ConfigureAwait(false);
                        await SendCloseAsync(1000).ConfigureAwait(false);
                    }
                    catch { }
                    Dispose();
                });
            }

            private Task SendCloseAsync(ushort code)
            {
                byte[] body = new byte[] { (byte)((code >> 8) & 0xFF), (byte)(code & 0xFF) };
                return SendFrameAsync(0x08, body);
            }

            private async Task SendFrameAsync(byte opcode, byte[] payload)
            {
                if (_closed) return;
                int len = payload == null ? 0 : payload.Length;
                int hdrLen = len < 126 ? 2 : (len <= 65535 ? 4 : 10);
                byte[] frame = new byte[hdrLen + len];
                frame[0] = (byte)(0x80 | (opcode & 0x0F));
                if (len < 126)
                {
                    frame[1] = (byte)len;
                }
                else if (len <= 65535)
                {
                    frame[1] = 126;
                    frame[2] = (byte)((len >> 8) & 0xFF);
                    frame[3] = (byte)(len & 0xFF);
                }
                else
                {
                    frame[1] = 127;
                    ulong ulen = (ulong)len;
                    for (int i = 0; i < 8; i++)
                    {
                        frame[2 + i] = (byte)((ulen >> ((7 - i) * 8)) & 0xFF);
                    }
                }
                if (len > 0) Buffer.BlockCopy(payload, 0, frame, hdrLen, len);

                await _sendLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (!_closed)
                    {
                        await _stream.WriteAsync(frame, 0, frame.Length).ConfigureAwait(false);
                        await _stream.FlushAsync().ConfigureAwait(false);
                    }
                }
                catch
                {
                    _closed = true;
                }
                finally
                {
                    _sendLock.Release();
                }
            }

            public void Dispose()
            {
                _closed = true;
                Authenticated = false;
                try { _stream.Dispose(); } catch { }
            }
        }
    }
}
