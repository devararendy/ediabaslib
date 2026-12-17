using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Android.Content;

namespace BmwDeepObd.Mcp
{
    /// <summary>
    /// Settings of the MCP server, stored in the shared preferences.
    /// </summary>
    public class McpConfig
    {
        private const string PrefsName = "pro_mcp";
        public const int DefaultPort = 8765;

        public bool Enabled { get; set; }
        public int Port { get; set; } = DefaultPort;
        // listen on all network interfaces (Wi-Fi, Tailscale, ...), otherwise only on 127.0.0.1
        public bool AllowNetwork { get; set; } = true;
        public bool AllowWrites { get; set; }
        public string Token { get; set; }

        public static McpConfig Load(Context context)
        {
            ISharedPreferences prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
            McpConfig config = new McpConfig
            {
                Enabled = prefs?.GetBoolean("enabled", false) ?? false,
                Port = prefs?.GetInt("port", DefaultPort) ?? DefaultPort,
                AllowNetwork = prefs?.GetBoolean("allow_network", true) ?? true,
                AllowWrites = prefs?.GetBoolean("allow_writes", false) ?? false,
                Token = prefs?.GetString("token", null),
            };

            if (config.Port < 1024 || config.Port > 65535)
            {
                config.Port = DefaultPort;
            }

            if (string.IsNullOrEmpty(config.Token))
            {
                config.Token = NewToken();
                config.Save(context);
            }

            return config;
        }

        public void Save(Context context)
        {
            ISharedPreferences prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
            ISharedPreferencesEditor editor = prefs?.Edit();
            if (editor == null)
            {
                return;
            }

            editor.PutBoolean("enabled", Enabled);
            editor.PutInt("port", Port);
            editor.PutBoolean("allow_network", AllowNetwork);
            editor.PutBoolean("allow_writes", AllowWrites);
            editor.PutString("token", Token ?? string.Empty);
            editor.Apply();
        }

        private const string CommPrefsName = "pro_mcp_comm";

        /// <summary>
        /// Stores the communication settings of the app, so that the service can work after Android restarted it
        /// without the main screen.
        /// </summary>
        public static void SaveCommSettings(Context context, BmwDeepObd.Pro.ProCommon.CommSettings settings)
        {
            ISharedPreferencesEditor editor = context.GetSharedPreferences(CommPrefsName, FileCreationMode.Private)?.Edit();
            if (editor == null || settings == null)
            {
                return;
            }

            editor.PutString("app_data_dir", settings.AppDataDir);
            editor.PutString("ecu_dir", settings.EcuDir);
            editor.PutString("bmw_dir", settings.BmwDir);
            editor.PutString("config_file", settings.ConfigFile);
            editor.PutString("simulation_dir", settings.SimulationDir);
            editor.PutInt("interface", (int)settings.Interface);
            editor.PutString("device_name", settings.DeviceName);
            editor.PutString("device_address", settings.DeviceAddress);
            editor.PutString("enet_ip", settings.EnetIp);
            editor.PutString("elm_wifi_ip", settings.ElmWifiIp);
            editor.PutString("deep_obd_wifi_ip", settings.DeepObdWifiIp);
            editor.PutInt("manufacturer", (int)ActivityCommon.SelectedManufacturer);
            editor.Apply();
        }

        public static BmwDeepObd.Pro.ProCommon.CommSettings LoadCommSettings(Context context, out ActivityCommon.ManufacturerType manufacturer)
        {
            ISharedPreferences prefs = context.GetSharedPreferences(CommPrefsName, FileCreationMode.Private);
            manufacturer = ActivityCommon.ManufacturerType.Bmw;
            if (prefs == null || string.IsNullOrEmpty(prefs.GetString("app_data_dir", null)))
            {
                return null;
            }

            manufacturer = (ActivityCommon.ManufacturerType)prefs.GetInt("manufacturer", (int)ActivityCommon.ManufacturerType.Bmw);
            return new BmwDeepObd.Pro.ProCommon.CommSettings
            {
                AppDataDir = prefs.GetString("app_data_dir", null),
                EcuDir = prefs.GetString("ecu_dir", null),
                BmwDir = prefs.GetString("bmw_dir", null),
                ConfigFile = prefs.GetString("config_file", null),
                SimulationDir = prefs.GetString("simulation_dir", null),
                Interface = (ActivityCommon.InterfaceType)prefs.GetInt("interface", (int)ActivityCommon.InterfaceType.None),
                DeviceName = prefs.GetString("device_name", null),
                DeviceAddress = prefs.GetString("device_address", null),
                EnetIp = prefs.GetString("enet_ip", null),
                ElmWifiIp = prefs.GetString("elm_wifi_ip", null),
                DeepObdWifiIp = prefs.GetString("deep_obd_wifi_ip", null),
            };
        }

        public static string NewToken()
        {
            byte[] data = RandomNumberGenerator.GetBytes(24);
            return Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
    }

    /// <summary>
    /// Model Context Protocol server (Streamable HTTP transport, JSON responses) on a plain TCP socket.
    /// One endpoint: POST /mcp with a JSON-RPC message, authenticated with a bearer token.
    /// </summary>
    public class McpServer
    {
        public const string EndpointPath = "/mcp";
        public const string ServerName = "deep-obd";
        private static readonly string[] SupportedProtocolVersions = { "2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05" };
        private const int MaxHeaderSize = 32 * 1024;
        private const int MaxBodySize = 1024 * 1024;
        private const int MaxClients = 16;
        // a connection that has not shown the token yet is closed quickly
        private const int UnauthenticatedTimeoutMs = 30000;
        private const int AuthenticatedTimeoutMs = 300000;
        private const int MaxLogEntries = 60;

        /// <summary>
        /// Plain UTF-8 output, quotes inside texts are not escaped as \u0022.
        /// </summary>
        public static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = false,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        public class LogEntry
        {
            public DateTime Time { get; set; }
            public string Client { get; set; }
            public string Text { get; set; }
            public bool Error { get; set; }
        }

        private static readonly object InstanceLock = new object();
        private static McpServer _instance;
        private static readonly List<LogEntry> LogList = new List<LogEntry>();

        private readonly McpConfig _config;
        private readonly McpTools _tools;
        private readonly string _version;
        private TcpListener _listener;
        private Thread _acceptThread;
        private volatile bool _stopping;
        private readonly List<TcpClient> _clients = new List<TcpClient>();

        public static event Action StateChanged;

        public static McpServer Instance
        {
            get
            {
                lock (InstanceLock)
                {
                    return _instance;
                }
            }
        }

        public static bool IsRunning => Instance != null;

        public static string LastError { get; private set; }

        public McpConfig Config => _config;

        public static List<LogEntry> GetLog()
        {
            lock (LogList)
            {
                return LogList.ToList();
            }
        }

        public static void AddLog(string client, string text, bool error = false)
        {
            lock (LogList)
            {
                LogList.Add(new LogEntry { Time = DateTime.Now, Client = client, Text = text, Error = error });
                while (LogList.Count > MaxLogEntries)
                {
                    LogList.RemoveAt(0);
                }
            }

            NotifyStateChanged();
        }

        public static void NotifyStateChanged()
        {
            try
            {
                StateChanged?.Invoke();
            }
            catch (Exception)
            {
                // ignored
            }
        }

        private McpServer(McpConfig config, McpTools tools, string version)
        {
            _config = config;
            _tools = tools;
            _version = version;
        }

        /// <summary>
        /// Starts the server, an already running server is stopped first.
        /// </summary>
        public static bool Start(McpConfig config, McpTools tools, string version)
        {
            Stop();
            McpServer server = new McpServer(config, tools, version);
            try
            {
                server.Listen();
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                AddLog(null, "Start failed: " + ex.Message, true);
                server.Close();
                return false;
            }

            lock (InstanceLock)
            {
                _instance = server;
            }

            LastError = null;
            AddLog(null, string.Format(CultureInfo.InvariantCulture, "Listening on {0}:{1}", config.AllowNetwork ? "0.0.0.0" : "127.0.0.1", config.Port));
            return true;
        }

        public static void Stop()
        {
            McpServer server;
            lock (InstanceLock)
            {
                server = _instance;
                _instance = null;
            }

            if (server != null)
            {
                server.Close();
                AddLog(null, "Stopped");
            }
        }

        private void Listen()
        {
            IPAddress address = _config.AllowNetwork ? IPAddress.Any : IPAddress.Loopback;
            _listener = new TcpListener(address, _config.Port);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start();
            _acceptThread = new Thread(AcceptLoop)
            {
                IsBackground = true,
                Name = "McpAccept"
            };
            _acceptThread.Start();
        }

        private void Close()
        {
            _stopping = true;
            try
            {
                _listener?.Stop();
            }
            catch (Exception)
            {
                // ignored
            }

            lock (_clients)
            {
                foreach (TcpClient client in _clients)
                {
                    try
                    {
                        client.Close();
                    }
                    catch (Exception)
                    {
                        // ignored
                    }
                }

                _clients.Clear();
            }

            _tools.AbortCurrentCall();
        }

        private void AcceptLoop()
        {
            while (!_stopping)
            {
                TcpClient client;
                try
                {
                    client = _listener.AcceptTcpClient();
                }
                catch (Exception)
                {
                    if (_stopping)
                    {
                        break;
                    }

                    Thread.Sleep(200);
                    continue;
                }

                lock (_clients)
                {
                    if (_clients.Count >= MaxClients)
                    {
                        try
                        {
                            client.Close();
                        }
                        catch (Exception)
                        {
                            // ignored
                        }

                        continue;
                    }

                    _clients.Add(client);
                }

                Thread thread = new Thread(() => HandleClient(client))
                {
                    IsBackground = true,
                    Name = "McpClient"
                };
                thread.Start();
            }
        }

        private class HttpRequest
        {
            public string Method { get; set; }
            public string Path { get; set; }
            public string Version { get; set; }
            public Dictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public byte[] Body { get; set; }

            public string Header(string name)
            {
                return Headers.TryGetValue(name, out string value) ? value : null;
            }
        }

        private void HandleClient(TcpClient client)
        {
            string remote = null;
            try
            {
                remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString();
                if (remote != null && remote.StartsWith("::ffff:", StringComparison.Ordinal))
                {
                    remote = remote.Substring(7);
                }

                client.NoDelay = true;
                client.ReceiveTimeout = UnauthenticatedTimeoutMs;
                using NetworkStream stream = client.GetStream();
                BufferedStream input = new BufferedStream(stream);
                bool authenticated = false;
                while (!_stopping)
                {
                    HttpRequest request = ReadRequest(input);
                    if (request == null)
                    {
                        break;
                    }

                    if (!authenticated && TokenMatches(_config.Token, BearerToken(request)))
                    {
                        authenticated = true;
                        client.ReceiveTimeout = AuthenticatedTimeoutMs;
                    }

                    bool keepAlive = !string.Equals(request.Version, "HTTP/1.0", StringComparison.OrdinalIgnoreCase) &&
                                     !string.Equals(request.Header("Connection"), "close", StringComparison.OrdinalIgnoreCase);
                    HandleRequest(stream, request, remote, keepAlive);
                    if (!keepAlive)
                    {
                        break;
                    }
                }
            }
            catch (Exception)
            {
                // connection closed
            }
            finally
            {
                lock (_clients)
                {
                    _clients.Remove(client);
                }

                try
                {
                    client.Close();
                }
                catch (Exception)
                {
                    // ignored
                }
            }
        }

        private static string ReadLine(Stream input, ref int total)
        {
            StringBuilder sb = new StringBuilder();
            while (true)
            {
                int value = input.ReadByte();
                if (value < 0)
                {
                    return sb.Length == 0 ? null : sb.ToString();
                }

                total++;
                if (total > MaxHeaderSize)
                {
                    throw new IOException("Header too large");
                }

                if (value == '\n')
                {
                    return sb.ToString().TrimEnd('\r');
                }

                sb.Append((char)value);
            }
        }

        private static void ReadExact(Stream input, byte[] buffer, int offset, int count)
        {
            while (count > 0)
            {
                int read = input.Read(buffer, offset, count);
                if (read <= 0)
                {
                    throw new IOException("Connection closed");
                }

                offset += read;
                count -= read;
            }
        }

        private static HttpRequest ReadRequest(Stream input)
        {
            int total = 0;
            string requestLine = ReadLine(input, ref total);
            while (requestLine != null && requestLine.Length == 0)
            {   // tolerate empty lines between requests
                requestLine = ReadLine(input, ref total);
            }

            if (requestLine == null)
            {
                return null;
            }

            string[] parts = requestLine.Split(' ');
            if (parts.Length < 3)
            {
                throw new IOException("Invalid request line");
            }

            HttpRequest request = new HttpRequest
            {
                Method = parts[0].ToUpperInvariant(),
                Path = parts[1],
                Version = parts[2],
            };

            while (true)
            {
                string line = ReadLine(input, ref total);
                if (line == null)
                {
                    throw new IOException("Connection closed");
                }

                if (line.Length == 0)
                {
                    break;
                }

                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    request.Headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
                }
            }

            string transferEncoding = request.Header("Transfer-Encoding");
            if (transferEncoding != null && transferEncoding.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                using MemoryStream body = new MemoryStream();
                while (true)
                {
                    string sizeLine = ReadLine(input, ref total) ?? throw new IOException("Connection closed");
                    int semicolon = sizeLine.IndexOf(';');
                    if (semicolon >= 0)
                    {
                        sizeLine = sizeLine.Substring(0, semicolon);
                    }

                    int size = int.Parse(sizeLine.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    if (size == 0)
                    {
                        // trailer
                        while (!string.IsNullOrEmpty(ReadLine(input, ref total)))
                        {
                        }
                        break;
                    }

                    if (body.Length + size > MaxBodySize)
                    {
                        throw new IOException("Body too large");
                    }

                    byte[] chunk = new byte[size];
                    ReadExact(input, chunk, 0, size);
                    body.Write(chunk, 0, size);
                    ReadLine(input, ref total);
                }

                request.Body = body.ToArray();
            }
            else
            {
                int length = 0;
                string lengthText = request.Header("Content-Length");
                if (!string.IsNullOrEmpty(lengthText))
                {
                    length = int.Parse(lengthText, CultureInfo.InvariantCulture);
                }

                if (length < 0 || length > MaxBodySize)
                {
                    throw new IOException("Body too large");
                }

                request.Body = new byte[length];
                ReadExact(input, request.Body, 0, length);
            }

            return request;
        }

        private static void WriteResponse(Stream stream, int status, string reason, string contentType, byte[] body, bool keepAlive,
            IDictionary<string, string> headers = null)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(string.Format(CultureInfo.InvariantCulture, "HTTP/1.1 {0} {1}\r\n", status, reason));
            if (!string.IsNullOrEmpty(contentType))
            {
                sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
            }

            sb.Append("Content-Length: ").Append((body?.Length ?? 0).ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            sb.Append("Cache-Control: no-store\r\n");
            sb.Append(keepAlive ? "Connection: keep-alive\r\n" : "Connection: close\r\n");
            if (headers != null)
            {
                foreach (KeyValuePair<string, string> header in headers)
                {
                    sb.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
                }
            }

            sb.Append("\r\n");
            byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
            stream.Write(head, 0, head.Length);
            if (body != null && body.Length > 0)
            {
                stream.Write(body, 0, body.Length);
            }

            stream.Flush();
        }

        private static void WriteText(Stream stream, int status, string reason, string text, bool keepAlive, IDictionary<string, string> headers = null)
        {
            WriteResponse(stream, status, reason, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(text ?? string.Empty), keepAlive, headers);
        }

        private static string BearerToken(HttpRequest request)
        {
            string auth = request.Header("Authorization") ?? string.Empty;
            return auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth.Substring(7).Trim() : null;
        }

        private static bool TokenMatches(string expected, string actual)
        {
            if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(actual))
            {
                return false;
            }

            byte[] a = Encoding.UTF8.GetBytes(expected);
            byte[] b = Encoding.UTF8.GetBytes(actual);
            return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
        }

        private void HandleRequest(Stream stream, HttpRequest request, string remote, bool keepAlive)
        {
            string path = request.Path ?? string.Empty;
            int query = path.IndexOf('?');
            if (query >= 0)
            {
                path = path.Substring(0, query);
            }

            if (path == "/" && request.Method == "GET")
            {
                WriteText(stream, 200, "OK", "Deep OBD MCP server. Endpoint: " + EndpointPath + " (Authorization: Bearer <token>)\n", keepAlive);
                return;
            }

            if (path.TrimEnd('/') != EndpointPath)
            {
                WriteText(stream, 404, "Not Found", "Not found\n", keepAlive);
                return;
            }

            // a browser page must never reach the vehicle (DNS rebinding), MCP clients send no origin
            string origin = request.Header("Origin");
            if (!string.IsNullOrEmpty(origin) && !origin.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                AddLog(remote, "Rejected request with origin " + origin, true);
                WriteText(stream, 403, "Forbidden", "Origin not allowed\n", keepAlive);
                return;
            }

            if (!TokenMatches(_config.Token, BearerToken(request)))
            {
                AddLog(remote, "Rejected request: missing or wrong token", true);
                WriteText(stream, 401, "Unauthorized", "Missing or wrong bearer token\n", keepAlive,
                    new Dictionary<string, string> { { "WWW-Authenticate", "Bearer realm=\"deep-obd\"" } });
                return;
            }

            switch (request.Method)
            {
                case "POST":
                    break;

                case "DELETE":
                    WriteResponse(stream, 200, "OK", null, null, keepAlive);
                    return;

                default:
                    // no server initiated stream
                    WriteText(stream, 405, "Method Not Allowed", "Use POST\n", keepAlive,
                        new Dictionary<string, string> { { "Allow", "POST, DELETE" } });
                    return;
            }

            JsonNode message;
            try
            {
                message = JsonNode.Parse(request.Body);
            }
            catch (Exception)
            {
                WriteJson(stream, ErrorResponse(null, -32700, "Parse error"), keepAlive, null);
                return;
            }

            if (message is JsonArray)
            {
                WriteJson(stream, ErrorResponse(null, -32600, "Batches are not supported"), keepAlive, null);
                return;
            }

            if (message is not JsonObject obj)
            {
                WriteJson(stream, ErrorResponse(null, -32600, "Invalid request"), keepAlive, null);
                return;
            }

            string method = obj["method"]?.GetValue<string>();
            JsonNode id = obj["id"];
            if (method == null || id == null)
            {   // notification or response from the client
                WriteResponse(stream, 202, "Accepted", null, null, keepAlive);
                return;
            }

            JsonObject paramsObj = obj["params"] as JsonObject;
            string sessionId = request.Header("Mcp-Session-Id");
            Dictionary<string, string> headers = null;
            JsonObject response;
            try
            {
                switch (method)
                {
                    case "initialize":
                    {
                        sessionId = Guid.NewGuid().ToString("N");
                        headers = new Dictionary<string, string> { { "Mcp-Session-Id", sessionId } };
                        string clientName = paramsObj?["clientInfo"]?["name"]?.GetValue<string>() ?? "client";
                        AddLog(remote, "Connected: " + clientName);
                        response = Result(id, Initialize(paramsObj));
                        break;
                    }

                    case "ping":
                        response = Result(id, new JsonObject());
                        break;

                    case "tools/list":
                        response = Result(id, new JsonObject { ["tools"] = _tools.ListTools(_config) });
                        break;

                    case "tools/call":
                    {
                        string name = paramsObj?["name"]?.GetValue<string>();
                        JsonObject arguments = paramsObj?["arguments"] as JsonObject ?? new JsonObject();
                        AddLog(remote, "Call " + name);
                        McpTools.CallResult callResult = _tools.Call(name, arguments, _config, remote);
                        if (callResult.Error)
                        {
                            AddLog(remote, name + ": " + callResult.Text, true);
                        }

                        JsonObject result = new JsonObject
                        {
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = callResult.Text }),
                            ["isError"] = callResult.Error,
                        };
                        response = Result(id, result);
                        break;
                    }

                    case "resources/list":
                        response = Result(id, new JsonObject { ["resources"] = new JsonArray() });
                        break;

                    case "prompts/list":
                        response = Result(id, new JsonObject { ["prompts"] = new JsonArray() });
                        break;

                    default:
                        response = ErrorResponse(id, -32601, "Method not found: " + method);
                        break;
                }
            }
            catch (McpTools.ToolArgumentException ex)
            {
                response = ErrorResponse(id, -32602, ex.Message);
            }
            catch (Exception ex)
            {
                response = ErrorResponse(id, -32603, ex.Message);
            }

            if (headers == null && !string.IsNullOrEmpty(sessionId))
            {
                headers = new Dictionary<string, string> { { "Mcp-Session-Id", sessionId } };
            }

            WriteJson(stream, response, keepAlive, headers);
        }

        private JsonObject Initialize(JsonObject paramsObj)
        {
            string requested = paramsObj?["protocolVersion"]?.GetValue<string>();
            string version = SupportedProtocolVersions.Contains(requested) ? requested : SupportedProtocolVersions[0];
            return new JsonObject
            {
                ["protocolVersion"] = version,
                ["capabilities"] = new JsonObject
                {
                    ["tools"] = new JsonObject { ["listChanged"] = false },
                },
                ["serverInfo"] = new JsonObject
                {
                    ["name"] = ServerName,
                    ["title"] = "Deep OBD",
                    ["version"] = _version ?? "1.0",
                },
                ["instructions"] = McpTools.Instructions,
            };
        }

        private static JsonObject Result(JsonNode id, JsonNode result)
        {
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id?.DeepClone(),
                ["result"] = result,
            };
        }

        private static JsonObject ErrorResponse(JsonNode id, int code, string message)
        {
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id?.DeepClone(),
                ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
            };
        }

        private static void WriteJson(Stream stream, JsonNode node, bool keepAlive, IDictionary<string, string> headers)
        {
            byte[] body = Encoding.UTF8.GetBytes(node.ToJsonString(JsonOptions));
            WriteResponse(stream, 200, "OK", "application/json", body, keepAlive, headers);
        }

        /// <summary>
        /// IPv4 addresses of the device that clients can use, e.g. wlan0 or tun0 (Tailscale).
        /// </summary>
        public static List<KeyValuePair<string, string>> GetLocalAddresses()
        {
            List<KeyValuePair<string, string>> addresses = new List<KeyValuePair<string, string>>();
            try
            {
                Java.Util.IEnumeration interfaces = Java.Net.NetworkInterface.NetworkInterfaces;
                while (interfaces != null && interfaces.HasMoreElements)
                {
                    if (interfaces.NextElement() is not Java.Net.NetworkInterface networkInterface || !networkInterface.IsUp || networkInterface.IsLoopback)
                    {
                        continue;
                    }

                    Java.Util.IEnumeration inetAddresses = networkInterface.InetAddresses;
                    while (inetAddresses != null && inetAddresses.HasMoreElements)
                    {
                        if (inetAddresses.NextElement() is Java.Net.Inet4Address inet4Address && !inet4Address.IsLoopbackAddress)
                        {
                            addresses.Add(new KeyValuePair<string, string>(networkInterface.Name ?? string.Empty, inet4Address.HostAddress));
                        }
                    }
                }
            }
            catch (Exception)
            {
                // ignored
            }

            // Wi-Fi and hotspot first, then VPN (Tailscale), mobile data last
            static int Rank(string name)
            {
                name = name?.ToLowerInvariant() ?? string.Empty;
                if (name.StartsWith("wlan") || name.StartsWith("swlan") || name.StartsWith("ap") || name.StartsWith("eth"))
                {
                    return 0;
                }

                if (name.StartsWith("tun") || name.StartsWith("tailscale") || name.StartsWith("wg"))
                {
                    return 1;
                }

                if (name.StartsWith("rmnet") || name.StartsWith("ccmni") || name.StartsWith("v4-rmnet"))
                {
                    return 3;
                }

                return 2;
            }

            return addresses.OrderBy(x => Rank(x.Key)).ToList();
        }
    }
}
