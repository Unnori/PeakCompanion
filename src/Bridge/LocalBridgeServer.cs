using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using BepInEx.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PeakCompanion.UI;

namespace PeakCompanion.Bridge
{
    public sealed class BridgeRequest
    {
        public string Id { get; set; }
        public string Method { get; set; }
        public JObject Params { get; set; }
        public Action<bool, object, string> Reply { get; set; }
    }

    /// <summary>
    /// 零外部依赖的本地 WebSocket (RFC 6455) + HTTP (/health, /status) 桥接服务器。
    /// 严格监听回环地址（默认 127.0.0.1），支持大帧（peak_scout PNG）与主线程安全派发。
    /// </summary>
    public sealed class LocalBridgeServer : IDisposable
    {
        private const string WsMagicGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        private const int MaxPortFallbackSpan = 20;

        private readonly string _host;
        private readonly int _configuredPort;
        private readonly bool _allowPortFallback;
        private int _port;
        private readonly string _authToken;
        private readonly ManualLogSource _log;
        private readonly Func<object> _helloFactory;
        private readonly Func<object> _statusFactory;

        private readonly ConcurrentQueue<BridgeRequest> _pendingRequests = new ConcurrentQueue<BridgeRequest>();
        private readonly object _clientsLock = new object();
        private readonly List<WsClientSession> _clients = new List<WsClientSession>();

        private TcpListener _listener;
        private Thread _acceptThread;
        private volatile bool _running;

        // 实时诊断状态与错误原因（供游戏内面板直接展示排查）
        private volatile string _lastStartupError = string.Empty;
        private volatile string _lastAuthError = string.Empty;
        private volatile string _lastDisconnectReason = string.Empty;
        private volatile string _lastRpcMethod = string.Empty;
        private volatile string _lastRpcError = string.Empty;
        private DateTime? _lastConnectedUtc;
        private DateTime? _lastDisconnectedUtc;
        private DateTime? _lastRpcUtc;
        private int _totalRequestsHandled;
        private int _authRejectionCount;

        public string Host => _host;
        public int Port => _port;
        public int ConfiguredPort => _configuredPort;
        public bool PortAutoShifted => _port != _configuredPort;
        public bool HasAuthToken => !string.IsNullOrEmpty(_authToken);
        public string WebSocketUrl => $"ws://{_host}:{_port}/peak";
        public string HealthUrl => $"http://{_host}:{_port}/health";
        public bool IsListening => _running;
        public string LastStartupError => _lastStartupError;
        public string LastAuthError => _lastAuthError;
        public string LastDisconnectReason => _lastDisconnectReason;
        public string LastRpcMethod => _lastRpcMethod;
        public string LastRpcError => _lastRpcError;
        public DateTime? LastConnectedUtc => _lastConnectedUtc;
        public DateTime? LastDisconnectedUtc => _lastDisconnectedUtc;
        public DateTime? LastRpcUtc => _lastRpcUtc;
        public int TotalRequestsHandled => _totalRequestsHandled;
        public int AuthRejectionCount => _authRejectionCount;
        public int ClientCount
        {
            get { lock (_clientsLock) return _clients.Count; }
        }

        public bool HasAnyError =>
            !string.IsNullOrEmpty(_lastStartupError) ||
            !string.IsNullOrEmpty(_lastAuthError) ||
            !string.IsNullOrEmpty(_lastRpcError);

        public event Action OnClientConnected;

        public LocalBridgeServer(
            string host,
            int port,
            string authToken,
            Func<object> helloFactory,
            Func<object> statusFactory,
            ManualLogSource log,
            bool allowPortFallback = true)
        {
            _host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
            _configuredPort = port > 0 && port < 65536 ? port : 18765;
            _port = _configuredPort;
            _allowPortFallback = allowPortFallback;
            _authToken = authToken ?? string.Empty;
            _helloFactory = helloFactory;
            _statusFactory = statusFactory;
            _log = log;
        }

        public void Start()
        {
            if (_running) return;
            IPAddress ip = IPAddress.Loopback;
            if (_host == "127.0.0.1" || _host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                ip = IPAddress.Loopback;
            else if (IPAddress.TryParse(_host, out IPAddress parsed))
                ip = parsed;

            int maxAttempts = _allowPortFallback ? (MaxPortFallbackSpan + 1) : 1;
            int lastAttemptPort = _configuredPort;

            for (int offset = 0; offset < maxAttempts; offset++)
            {
                int candidate = _configuredPort + offset;
                if (candidate > 65535) break;
                lastAttemptPort = candidate;

                TcpListener listener = null;
                try
                {
                    listener = new TcpListener(ip, candidate);
                    try
                    {
                        // Windows 下使用独占绑定，防止本地多开（LocalMultiplayer）第二个 PEAK 窗口抢占同一端口导致桥接串线
                        listener.Server.ExclusiveAddressUse = true;
                    }
                    catch { }
                    listener.Start();

                    _listener = listener;
                    _port = candidate;
                    _running = true;
                    _lastStartupError = string.Empty;

                    _acceptThread = new Thread(AcceptLoop)
                    {
                        IsBackground = true,
                        Name = "PeakCompanion.BridgeAccept"
                    };
                    _acceptThread.Start();

                    if (candidate != _configuredPort)
                    {
                        _log?.LogInfo($"[Bridge] 默认端口 {_configuredPort} 已被占用，已自动顺延监听 ws://{ip}:{_port}/peak （HTTP 健康检查 http://{ip}:{_port}/health）");
                    }
                    else
                    {
                        _log?.LogInfo($"[Bridge] 本地桥接已监听 ws://{ip}:{_port}/peak （HTTP 健康检查 http://{ip}:{_port}/health）");
                    }
                    return;
                }
                catch (SocketException sex)
                {
                    try { listener?.Stop(); } catch { }
                    if (sex.SocketErrorCode == SocketError.AddressAlreadyInUse && offset + 1 < maxAttempts && candidate + 1 <= 65535)
                    {
                        continue;
                    }

                    _running = false;
                    if (sex.SocketErrorCode == SocketError.AddressAlreadyInUse)
                    {
                        _lastStartupError = _allowPortFallback
                            ? Loc.F(
                                "端口 {0} 至 {1} 均已被占用，请更换端口并重启桥接。",
                                "Ports {0} to {1} are all in use. Pick another port and restart bridge.",
                                _configuredPort, lastAttemptPort)
                            : Loc.F(
                                "端口 {0} 已被其他窗口或进程占用，请更换端口或释放占用后再试。",
                                "Port {0} is already in use by another window or process.",
                                candidate);
                    }
                    else if (sex.SocketErrorCode == SocketError.AccessDenied)
                    {
                        _lastStartupError = Loc.F(
                            "系统拒绝监听 {0}:{1}，请使用 127.0.0.1 与 1024 以上端口。",
                            "Access denied binding {0}:{1}. Use 127.0.0.1 with port >= 1024.",
                            _host, candidate);
                    }
                    else
                    {
                        _lastStartupError = Loc.F("Socket 启动失败 ({0})：{1}", "Socket failed ({0}): {1}", sex.SocketErrorCode, sex.Message);
                    }
                    _log?.LogError($"[Bridge] 启动本地桥接失败: {_lastStartupError}");
                    return;
                }
                catch (Exception ex)
                {
                    try { listener?.Stop(); } catch { }
                    _running = false;
                    _lastStartupError = Loc.F("桥接启动异常：{0}", "Bridge startup error: {0}", ex.Message);
                    _log?.LogError($"[Bridge] 启动本地桥接失败（端口 {candidate}）: {ex.Message}");
                    return;
                }
            }
        }

        public void RecordRpcHandled(string method, bool ok, string error)
        {
            _lastRpcMethod = method ?? string.Empty;
            _lastRpcUtc = DateTime.UtcNow;
            Interlocked.Increment(ref _totalRequestsHandled);
            _lastRpcError = ok ? string.Empty : ($"{method}: {error ?? "unknown error"}");
        }

        /// <summary>
        /// 后台线程执行真实本地 TCP + HTTP /health 探针自检，返回中/英双语诊断报告。
        /// </summary>
        public void RunSelfDiagnosticAsync(Action<bool, string> onCompleted)
        {
            bool isZh = Loc.IsChinese;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var sb = new StringBuilder();
                bool overallOk = true;
                try
                {
                    sb.AppendLine(isZh
                        ? $"检测时间：{DateTime.Now:HH:mm:ss} ｜ 目标：{WebSocketUrl}"
                        : $"Time: {DateTime.Now:HH:mm:ss} | Target: {WebSocketUrl}");
                    if (!_running)
                    {
                        overallOk = false;
                        sb.AppendLine(isZh
                            ? $"[失败] 监听未运行：{(_lastStartupError ?? "服务未启动")}"
                            : $"[FAIL] Listener stopped: {(_lastStartupError ?? "Not started")}");
                        onCompleted?.Invoke(false, sb.ToString().TrimEnd());
                        return;
                    }
                    sb.AppendLine(isZh
                        ? $"[通过] 本地监听 Socket 正常 · 127.0.0.1:{_port}"
                        : $"[OK] Local listener active · 127.0.0.1:{_port}");

                    // 实发一次本机 TCP + HTTP GET /health 探针（附带配置的 token）
                    string query = HasAuthToken ? $"/health?token={Uri.EscapeDataString(_authToken)}" : "/health";
                    using (var probe = new TcpClient())
                    {
                        var ar = probe.BeginConnect(_host == "localhost" ? "127.0.0.1" : _host, _port, null, null);
                        if (!ar.AsyncWaitHandle.WaitOne(1500))
                        {
                            overallOk = false;
                            sb.AppendLine(isZh
                                ? "[失败] 本机回环连接超时 1.5s，请检查防火墙设置。"
                                : "[FAIL] Loopback connection timed out (1.5s); check firewall.");
                        }
                        else
                        {
                            probe.EndConnect(ar);
                            probe.ReceiveTimeout = 1500;
                            probe.SendTimeout = 1500;
                            NetworkStream ns = probe.GetStream();
                            string req = $"GET {query} HTTP/1.1\r\nHost: {_host}:{_port}\r\nConnection: close\r\n\r\n";
                            byte[] reqBytes = Encoding.ASCII.GetBytes(req);
                            ns.Write(reqBytes, 0, reqBytes.Length);
                            ns.Flush();

                            using (var reader = new StreamReader(ns, Encoding.UTF8))
                            {
                                string resp = reader.ReadToEnd();
                                if (resp.IndexOf("200 OK", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    sb.AppendLine(isZh
                                        ? "[通过] HTTP /health 响应 200 OK"
                                        : "[OK] HTTP /health returned 200 OK");
                                }
                                else if (resp.IndexOf("401", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    overallOk = false;
                                    sb.AppendLine(isZh
                                        ? "[失败] HTTP /health 返回 401 令牌校验未通过"
                                        : "[FAIL] HTTP /health returned 401 Unauthorized");
                                }
                                else
                                {
                                    overallOk = false;
                                    string[] lines = resp.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                                    string firstLine = lines.Length > 0 ? lines[0] : (isZh ? "空响应" : "Empty response");
                                    sb.AppendLine(isZh
                                        ? $"[失败] HTTP /health 返回异常：{firstLine}"
                                        : $"[FAIL] Unexpected HTTP /health response: {firstLine}");
                                }
                            }
                        }
                    }

                    int clients = ClientCount;
                    if (clients > 0)
                    {
                        sb.AppendLine(isZh
                            ? $"[已连] 当前有 {clients} 个 Coopanion / Cortico 客户端在线。"
                            : $"[LIVE] {clients} Coopanion / Cortico client(s) connected.");
                    }
                    else
                    {
                        sb.AppendLine(isZh
                            ? "[提示] 桥接健康，等待 Coopanion / Cortico 连入。"
                            : "[INFO] Bridge healthy; waiting for Coopanion / Cortico.");
                        sb.AppendLine(isZh
                            ? $"       请确认 worlds.peak 端口为 {_port}{(HasAuthToken ? " 且 Token 一致" : " · 未设 Token")}。"
                            : $"       Ensure worlds.peak uses port {_port}{(HasAuthToken ? " with matching Token" : " · No Token")}.");
                    }

                    if (!string.IsNullOrEmpty(_lastAuthError))
                    {
                        sb.AppendLine(isZh
                            ? $"[警告] 鉴权拦截 {_authRejectionCount} 次：{_lastAuthError}"
                            : $"[WARN] Auth rejected {_authRejectionCount}x: {_lastAuthError}");
                    }
                    if (!string.IsNullOrEmpty(_lastDisconnectReason))
                    {
                        sb.AppendLine(isZh
                            ? $"[记录] 最近断开：{_lastDisconnectReason}"
                            : $"[LOG] Last disconnect: {_lastDisconnectReason}");
                    }
                }
                catch (Exception ex)
                {
                    overallOk = false;
                    sb.AppendLine(isZh
                        ? $"[异常] 自检探针失败：{ex.Message}"
                        : $"[ERR] Self-test failed: {ex.Message}");
                }

                onCompleted?.Invoke(overallOk, sb.ToString().TrimEnd());
            });
        }

        public bool TryDequeueRequest(out BridgeRequest req)
        {
            return _pendingRequests.TryDequeue(out req);
        }

        public void BroadcastEvent(string eventName, object payload)
        {
            if (!_running) return;
            string json = JsonConvert.SerializeObject(new
            {
                kind = "event",
                @event = eventName,
                ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                payload
            });

            List<WsClientSession> snapshot;
            lock (_clientsLock)
            {
                if (_clients.Count == 0) return;
                snapshot = new List<WsClientSession>(_clients);
            }

            for (int i = 0; i < snapshot.Count; i++)
            {
                snapshot[i].SendText(json);
            }
        }

        public void Dispose()
        {
            _running = false;
            try { _listener?.Stop(); } catch { }
            try
            {
                if (_acceptThread != null && _acceptThread.IsAlive)
                {
                    _acceptThread.Join(150);
                }
            }
            catch { }

            List<WsClientSession> snapshot;
            lock (_clientsLock)
            {
                snapshot = new List<WsClientSession>(_clients);
                _clients.Clear();
            }
            for (int i = 0; i < snapshot.Count; i++)
            {
                snapshot[i].Close();
            }
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    TcpClient client = _listener.AcceptTcpClient();
                    client.NoDelay = true;
                    ThreadPool.QueueUserWorkItem(_ => HandleClient(client));
                }
                catch (SocketException)
                {
                    if (!_running) break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (_running) _log?.LogWarning($"[Bridge] Accept 异常: {ex.Message}");
                }
            }
        }

        private void HandleClient(TcpClient tcp)
        {
            WsClientSession session = null;
            try
            {
                NetworkStream stream = tcp.GetStream();
                stream.ReadTimeout = 5000;
                if (!TryReadHttpHeader(stream, out string requestLine, out Dictionary<string, string> headers))
                {
                    tcp.Close();
                    return;
                }

                string[] parts = requestLine.Split(' ');
                string pathAndQuery = parts.Length >= 2 ? parts[1] : "/";
                string path = pathAndQuery.Split('?')[0];

                if (!CheckToken(pathAndQuery, headers))
                {
                    Interlocked.Increment(ref _authRejectionCount);
                    _lastAuthError = Loc.F(
                        "访问 {0} 时 Token 校验失败 (401)，请核对 bridgeToken。",
                        "Auth token mismatch (401) on {0}; verify bridgeToken.",
                        path);
                    WriteHttpResponse(stream, "401 Unauthorized", "{\"ok\":false,\"error\":\"unauthorized\"}");
                    tcp.Close();
                    return;
                }

                bool isWebSocket = headers.TryGetValue("upgrade", out string upg) &&
                                   upg.IndexOf("websocket", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                   headers.TryGetValue("sec-websocket-key", out string wsKey) &&
                                   !string.IsNullOrWhiteSpace(wsKey);

                if (!isWebSocket)
                {
                    HandleHttpRequest(stream, path);
                    tcp.Close();
                    return;
                }

                // RFC 6455 WebSocket 握手
                string acceptKey = ComputeWebSocketAccept(headers["sec-websocket-key"].Trim());
                string handshake =
                    "HTTP/1.1 101 Switching Protocols\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Connection: Upgrade\r\n" +
                    $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n";
                byte[] handshakeBytes = Encoding.ASCII.GetBytes(handshake);
                stream.Write(handshakeBytes, 0, handshakeBytes.Length);
                stream.Flush();
                stream.ReadTimeout = Timeout.Infinite;

                session = new WsClientSession(tcp, stream, _log);
                lock (_clientsLock) _clients.Add(session);
                _lastConnectedUtc = DateTime.UtcNow;
                _lastAuthError = string.Empty;
                _log?.LogInfo($"[Bridge] Cortico World 客户端已连接（当前连接数：{ClientCount}）。");

                // 立即推送 hello
                if (_helloFactory != null)
                {
                    string helloJson = JsonConvert.SerializeObject(new
                    {
                        kind = "event",
                        @event = "hello",
                        ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        payload = _helloFactory()
                    });
                    session.SendText(helloJson);
                }

                try { OnClientConnected?.Invoke(); } catch { }

                session.ReadLoop(msg => OnClientTextMessage(session, msg));
            }
            catch (Exception ex)
            {
                if (_running)
                {
                    _lastDisconnectReason = Loc.F("连接断开：{0}", "Session closed: {0}", ex.Message);
                    _log?.LogDebug($"[Bridge] 客户端会话结束: {ex.Message}");
                }
            }
            finally
            {
                if (session != null)
                {
                    lock (_clientsLock) _clients.Remove(session);
                    session.Close();
                    _lastDisconnectedUtc = DateTime.UtcNow;
                    if (string.IsNullOrEmpty(_lastDisconnectReason))
                    {
                        _lastDisconnectReason = Loc.F("客户端正常断开 · {0}", "Client disconnected · {0}", DateTime.Now.ToString("HH:mm:ss"));
                    }
                    _log?.LogInfo($"[Bridge] Cortico World 客户端已断开（当前连接数：{ClientCount}）。");
                }
                else
                {
                    try { tcp.Close(); } catch { }
                }
            }
        }

        private void HandleHttpRequest(NetworkStream stream, string path)
        {
            if (path.Equals("/health", StringComparison.OrdinalIgnoreCase))
            {
                string body = JsonConvert.SerializeObject(new
                {
                    ok = true,
                    mod = "PeakCompanion",
                    version = Plugin.PluginVersion,
                    clients = ClientCount
                });
                WriteHttpResponse(stream, "200 OK", body);
                return;
            }

            if (path.Equals("/status", StringComparison.OrdinalIgnoreCase))
            {
                object snap = _statusFactory != null ? _statusFactory() : null;
                string body = JsonConvert.SerializeObject(new { ok = true, status = snap });
                WriteHttpResponse(stream, "200 OK", body);
                return;
            }

            WriteHttpResponse(stream, "404 Not Found", "{\"ok\":false,\"error\":\"not_found\"}");
        }

        private void OnClientTextMessage(WsClientSession session, string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            try
            {
                JObject obj = JObject.Parse(raw);
                string kind = obj.Value<string>("kind") ?? "request";
                if (!kind.Equals("request", StringComparison.OrdinalIgnoreCase)) return;

                string id = obj.Value<string>("id") ?? Guid.NewGuid().ToString("N");
                string method = obj.Value<string>("method") ?? string.Empty;
                JObject p = obj["params"] as JObject ?? new JObject();

                _pendingRequests.Enqueue(new BridgeRequest
                {
                    Id = id,
                    Method = method,
                    Params = p,
                    Reply = (ok, result, error) =>
                    {
                        string resp = JsonConvert.SerializeObject(new
                        {
                            kind = "response",
                            id,
                            ok,
                            result,
                            error
                        });
                        session.SendText(resp);
                    }
                });
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[Bridge] 解析客户端消息失败: {ex.Message}");
            }
        }

        private bool CheckToken(string pathAndQuery, Dictionary<string, string> headers)
        {
            if (string.IsNullOrEmpty(_authToken)) return true;

            if (headers.TryGetValue("authorization", out string auth))
            {
                string trimmed = auth.Trim();
                if (trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(trimmed.Substring(7).Trim(), _authToken, StringComparison.Ordinal))
                        return true;
                }
            }

            int qIdx = pathAndQuery.IndexOf('?');
            if (qIdx >= 0 && qIdx + 1 < pathAndQuery.Length)
            {
                string[] pairs = pathAndQuery.Substring(qIdx + 1).Split('&');
                for (int i = 0; i < pairs.Length; i++)
                {
                    string[] kv = pairs[i].Split('=');
                    if (kv.Length == 2 && kv[0] == "token" && Uri.UnescapeDataString(kv[1]) == _authToken)
                        return true;
                }
            }
            return false;
        }

        private static bool TryReadHttpHeader(NetworkStream stream, out string requestLine, out Dictionary<string, string> headers)
        {
            requestLine = null;
            headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var ms = new MemoryStream();
            byte[] buf = new byte[1];
            int matched = 0;
            while (ms.Length < 16384)
            {
                int read = stream.Read(buf, 0, 1);
                if (read <= 0) return false;
                byte b = buf[0];
                ms.WriteByte(b);

                if ((matched == 0 || matched == 2) && b == '\r') matched++;
                else if ((matched == 1 || matched == 3) && b == '\n') matched++;
                else matched = b == '\r' ? 1 : 0;

                if (matched == 4) break;
            }

            string text = Encoding.ASCII.GetString(ms.ToArray());
            string[] lines = text.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return false;

            requestLine = lines[0];
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;
                string k = lines[i].Substring(0, colon).Trim();
                string v = lines[i].Substring(colon + 1).Trim();
                headers[k] = v;
            }
            return true;
        }

        private static void WriteHttpResponse(NetworkStream stream, string status, string jsonBody)
        {
            byte[] body = Encoding.UTF8.GetBytes(jsonBody ?? "{}");
            string head =
                $"HTTP/1.1 {status}\r\n" +
                "Content-Type: application/json; charset=utf-8\r\n" +
                $"Content-Length: {body.Length}\r\n" +
                "Connection: close\r\n\r\n";
            byte[] headBytes = Encoding.ASCII.GetBytes(head);
            stream.Write(headBytes, 0, headBytes.Length);
            stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        private static string ComputeWebSocketAccept(string secKey)
        {
            using (SHA1 sha1 = SHA1.Create())
            {
                byte[] hash = sha1.ComputeHash(Encoding.ASCII.GetBytes(secKey + WsMagicGuid));
                return Convert.ToBase64String(hash);
            }
        }

        private sealed class WsClientSession
        {
            private readonly TcpClient _tcp;
            private readonly NetworkStream _stream;
            private readonly ManualLogSource _log;
            private readonly object _writeLock = new object();
            private volatile bool _closed;

            public WsClientSession(TcpClient tcp, NetworkStream stream, ManualLogSource log)
            {
                _tcp = tcp;
                _stream = stream;
                _log = log;
            }

            public void ReadLoop(Action<string> onText)
            {
                var fragmented = new MemoryStream();
                bool inFragment = false;

                while (!_closed)
                {
                    if (!ReadExact(_stream, 2, out byte[] header)) break;

                    bool fin = (header[0] & 0x80) != 0;
                    int opcode = header[0] & 0x0F;
                    bool masked = (header[1] & 0x80) != 0;
                    long payloadLen = header[1] & 0x7F;

                    if (payloadLen == 126)
                    {
                        if (!ReadExact(_stream, 2, out byte[] ext)) break;
                        payloadLen = (ext[0] << 8) | ext[1];
                    }
                    else if (payloadLen == 127)
                    {
                        if (!ReadExact(_stream, 8, out byte[] ext)) break;
                        payloadLen = 0;
                        for (int i = 0; i < 8; i++)
                            payloadLen = (payloadLen << 8) | ext[i];
                    }

                    // 限制单帧最大 4MB，防异常大包
                    if (payloadLen < 0 || payloadLen > 4 * 1024 * 1024) break;

                    byte[] maskKey = null;
                    if (masked && !ReadExact(_stream, 4, out maskKey)) break;

                    byte[] payload = payloadLen > 0 ? new byte[payloadLen] : Array.Empty<byte>();
                    if (payloadLen > 0 && !ReadExactInto(_stream, payload)) break;

                    if (masked && maskKey != null)
                    {
                        for (int i = 0; i < payload.Length; i++)
                            payload[i] = (byte)(payload[i] ^ maskKey[i & 3]);
                    }

                    if (opcode == 0x8) // Close
                    {
                        SendControlFrame(0x8, Array.Empty<byte>());
                        break;
                    }
                    if (opcode == 0x9) // Ping -> Pong
                    {
                        SendControlFrame(0xA, payload);
                        continue;
                    }
                    if (opcode == 0xA) // Pong
                    {
                        continue;
                    }

                    if (opcode == 0x1) // Text
                    {
                        if (fin)
                        {
                            onText(Encoding.UTF8.GetString(payload));
                        }
                        else
                        {
                            fragmented.SetLength(0);
                            fragmented.Write(payload, 0, payload.Length);
                            inFragment = true;
                        }
                    }
                    else if (opcode == 0x0 && inFragment) // Continuation
                    {
                        fragmented.Write(payload, 0, payload.Length);
                        if (fin)
                        {
                            inFragment = false;
                            onText(Encoding.UTF8.GetString(fragmented.ToArray()));
                            fragmented.SetLength(0);
                        }
                    }
                }
            }

            public void SendText(string text)
            {
                if (_closed || text == null) return;
                byte[] payload = Encoding.UTF8.GetBytes(text);
                SendFrame(0x1, payload);
            }

            private void SendControlFrame(byte opcode, byte[] payload)
            {
                SendFrame(opcode, payload ?? Array.Empty<byte>());
            }

            private void SendFrame(byte opcode, byte[] payload)
            {
                if (_closed) return;
                try
                {
                    lock (_writeLock)
                    {
                        if (_closed) return;
                        byte b0 = (byte)(0x80 | (opcode & 0x0F));
                        int len = payload.Length;
                        byte[] header;

                        if (len <= 125)
                        {
                            header = new[] { b0, (byte)len };
                        }
                        else if (len <= 65535)
                        {
                            header = new[] { b0, (byte)126, (byte)((len >> 8) & 0xFF), (byte)(len & 0xFF) };
                        }
                        else
                        {
                            long l64 = len;
                            header = new byte[10];
                            header[0] = b0;
                            header[1] = 127;
                            for (int i = 0; i < 8; i++)
                                header[9 - i] = (byte)((l64 >> (i * 8)) & 0xFF);
                        }

                        _stream.Write(header, 0, header.Length);
                        if (len > 0) _stream.Write(payload, 0, len);
                        _stream.Flush();
                    }
                }
                catch (Exception ex)
                {
                    _log?.LogDebug($"[Bridge] 发送 WebSocket 帧失败: {ex.Message}");
                    Close();
                }
            }

            public void Close()
            {
                if (_closed) return;
                _closed = true;
                try { _stream.Close(); } catch { }
                try { _tcp.Close(); } catch { }
            }

            private static bool ReadExact(NetworkStream stream, int count, out byte[] buffer)
            {
                buffer = new byte[count];
                return ReadExactInto(stream, buffer);
            }

            private static bool ReadExactInto(NetworkStream stream, byte[] buffer)
            {
                int offset = 0;
                while (offset < buffer.Length)
                {
                    int n = stream.Read(buffer, offset, buffer.Length - offset);
                    if (n <= 0) return false;
                    offset += n;
                }
                return true;
            }
        }
    }
}
