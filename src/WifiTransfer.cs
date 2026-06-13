using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace WifiTransfer
{
    internal sealed class SharedFile
    {
        public string Id;
        public string Name;
        public string Path;
        public long Size;
        public DateTime Created;
    }

    internal sealed class TextItem
    {
        public string Id;
        public string Text;
        public DateTime Created;
    }

    internal sealed class Request
    {
        public string Method;
        public string Path;
        public Dictionary<string, string> Query = new Dictionary<string, string>();
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public NetworkStream Stream;
        public IPEndPoint Remote;
        public long ContentLength;
    }

    internal static class Program
    {
        private static readonly object Sync = new object();
        private static readonly Dictionary<string, SharedFile> SharedFiles = new Dictionary<string, SharedFile>();
        private static readonly List<SharedFile> ReceivedFiles = new List<SharedFile>();
        private static readonly List<TextItem> Texts = new List<TextItem>();
        private static readonly Dictionary<string, DateTime> Sessions = new Dictionary<string, DateTime>();
        private static readonly Dictionary<string, DateTime> Clients = new Dictionary<string, DateTime>();
        private static readonly ManualResetEvent StopEvent = new ManualResetEvent(false);
        private static readonly string SettingsDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WifiTransfer");
        private static readonly string SettingsPath = Path.Combine(SettingsDirectory, "receive-directory.txt");
        private static string ReceiveDirectory;
        private static TcpListener Listener;
        private static string AccessToken;
        private static string AccessCode;
        private static string LanIp;
        private static int Port;

        [STAThread]
        private static void Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            ReceiveDirectory = LoadReceiveDirectory();
            Directory.CreateDirectory(ReceiveDirectory);
            AccessToken = RandomToken(24);
            AccessCode = RandomCode();
            LanIp = FindLanAddress();
            Port = StartListener();

            string localUrl = "http://127.0.0.1:" + Port + "/";
            string lanUrl = "http://" + LanIp + ":" + Port + "/";
            Console.Title = "局域网快传";
            Console.WriteLine("局域网快传已启动");
            Console.WriteLine("手机访问地址: " + lanUrl);
            Console.WriteLine("连接码: " + AccessCode);
            Console.WriteLine("关闭此窗口即可停止服务。");

            Thread acceptThread = new Thread(AcceptLoop);
            acceptThread.IsBackground = true;
            acceptThread.Start();

            bool openBrowser = args.Length == 0 || Array.IndexOf(args, "--no-browser") < 0;
            if (openBrowser)
            {
                try { Process.Start(localUrl); }
                catch { }
            }

            Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs cancelArgs)
            {
                cancelArgs.Cancel = true;
                StopEvent.Set();
            };

            StopEvent.WaitOne();
            try { Listener.Stop(); } catch { }
        }

        private static int StartListener()
        {
            for (int port = 8765; port < 8800; port++)
            {
                try
                {
                    Listener = new TcpListener(IPAddress.Any, port);
                    Listener.Start();
                    return port;
                }
                catch (SocketException) { }
            }
            throw new InvalidOperationException("无法找到可用端口（8765-8799）。");
        }

        private static void AcceptLoop()
        {
            while (!StopEvent.WaitOne(0))
            {
                try
                {
                    TcpClient client = Listener.AcceptTcpClient();
                    client.NoDelay = true;
                    client.ReceiveBufferSize = 4 * 1024 * 1024;
                    client.SendBufferSize = 4 * 1024 * 1024;
                    client.ReceiveTimeout = 30 * 60 * 1000;
                    client.SendTimeout = 30 * 60 * 1000;
                    ThreadPool.QueueUserWorkItem(delegate { HandleClient(client); });
                }
                catch
                {
                    if (!StopEvent.WaitOne(0)) Thread.Sleep(100);
                }
            }
        }

        private static void HandleClient(TcpClient client)
        {
            using (client)
            {
                try
                {
                    Request request = ParseRequest(client);
                    if (request == null) return;
                    Route(request);
                }
                catch (Exception ex)
                {
                    try { WriteJson(client.GetStream(), 500, "{\"error\":\"" + Json(ex.Message) + "\"}"); }
                    catch { }
                }
            }
        }

        private static Request ParseRequest(TcpClient client)
        {
            NetworkStream stream = client.GetStream();
            string first = ReadLine(stream);
            if (String.IsNullOrEmpty(first)) return null;
            string[] parts = first.Split(' ');
            if (parts.Length < 2) return null;

            Request request = new Request();
            request.Method = parts[0].ToUpperInvariant();
            request.Stream = stream;
            request.Remote = (IPEndPoint)client.Client.RemoteEndPoint;
            ParseTarget(parts[1], request);

            string line;
            while (!String.IsNullOrEmpty(line = ReadLine(stream)))
            {
                int colon = line.IndexOf(':');
                if (colon > 0) request.Headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
            }
            string length;
            if (request.Headers.TryGetValue("Content-Length", out length))
                Int64.TryParse(length, out request.ContentLength);
            return request;
        }

        private static void ParseTarget(string target, Request request)
        {
            int question = target.IndexOf('?');
            request.Path = Uri.UnescapeDataString(question >= 0 ? target.Substring(0, question) : target);
            if (question < 0) return;
            foreach (string pair in target.Substring(question + 1).Split('&'))
            {
                if (String.IsNullOrEmpty(pair)) continue;
                int equals = pair.IndexOf('=');
                string key = Uri.UnescapeDataString(equals >= 0 ? pair.Substring(0, equals) : pair);
                string value = Uri.UnescapeDataString(equals >= 0 ? pair.Substring(equals + 1) : "");
                request.Query[key] = value;
            }
        }

        private static void Route(Request r)
        {
            if (r.Method == "GET" && r.Path == "/") { WriteResource(r.Stream, "index.html", "text/html; charset=utf-8"); return; }
            if (r.Method == "GET" && r.Path == "/app.js") { WriteResource(r.Stream, "app.js", "application/javascript; charset=utf-8"); return; }
            if (r.Method == "GET" && r.Path == "/styles.css") { WriteResource(r.Stream, "styles.css", "text/css; charset=utf-8"); return; }
            if (r.Method == "GET" && r.Path == "/api/qr.svg") { WriteQr(r); return; }
            if (r.Method == "POST" && r.Path == "/api/session") { CreateSession(r); return; }

            string sid = SessionId(r);
            bool local = IsLocal(r);
            if (!local && !ValidSession(sid)) { WriteJson(r.Stream, 401, "{\"error\":\"请先连接\"}"); return; }
            TouchClient(r, sid);

            if (r.Method == "GET" && r.Path == "/api/state") { WriteState(r, local); return; }
            if (r.Method == "POST" && r.Path == "/api/upload") { Upload(r, local); return; }
            if (r.Method == "POST" && r.Path == "/api/text") { AddText(r); return; }
            if (r.Method == "GET" && r.Path.StartsWith("/api/files/")) { Download(r); return; }
            if (r.Method == "DELETE" && r.Path.StartsWith("/api/files/")) { RemoveShared(r, local); return; }
            if (r.Method == "POST" && r.Path == "/api/open-folder") { OpenFolder(r, local); return; }
            if (r.Method == "POST" && r.Path == "/api/choose-folder") { ChooseFolder(r, local); return; }
            if (r.Method == "POST" && r.Path == "/api/stop") { Stop(r, local); return; }
            WriteJson(r.Stream, 404, "{\"error\":\"未找到\"}");
        }

        private static void CreateSession(Request r)
        {
            string body = ReadBodyText(r, 2048);
            string credential = FormValue(body, "credential");
            if (!IsLocal(r) && credential != AccessToken && credential != AccessCode)
            {
                WriteJson(r.Stream, 403, "{\"error\":\"连接码错误\"}");
                return;
            }
            string sid = RandomToken(24);
            lock (Sync) Sessions[sid] = DateTime.UtcNow;
            WriteJson(r.Stream, 200, "{\"sid\":\"" + sid + "\",\"host\":" + Bool(IsLocal(r)) + "}");
        }

        private static void WriteState(Request r, bool local)
        {
            StringBuilder json = new StringBuilder();
            lock (Sync)
            {
                CleanClients();
                json.Append("{\"host\":").Append(Bool(local));
                json.Append(",\"lanUrl\":\"http://").Append(Json(LanIp)).Append(":").Append(Port).Append("/\"");
                json.Append(",\"code\":\"").Append(local ? AccessCode : "").Append("\"");
                json.Append(",\"directory\":\"").Append(local ? Json(ReceiveDirectory) : "").Append("\"");
                json.Append(",\"clients\":").Append(Clients.Count);
                json.Append(",\"shared\":[");
                bool first = true;
                foreach (SharedFile file in SharedFiles.Values)
                {
                    if (!File.Exists(file.Path)) continue;
                    if (!first) json.Append(',');
                    first = false;
                    AppendFile(json, file);
                }
                json.Append("],\"received\":[");
                first = true;
                if (local)
                {
                    foreach (SharedFile file in ReceivedFiles)
                    {
                        if (!first) json.Append(',');
                        first = false;
                        AppendFile(json, file);
                    }
                }
                json.Append("],\"texts\":[");
                first = true;
                foreach (TextItem item in Texts)
                {
                    if (!first) json.Append(',');
                    first = false;
                    json.Append("{\"id\":\"").Append(item.Id).Append("\",\"text\":\"").Append(Json(item.Text))
                        .Append("\",\"time\":\"").Append(item.Created.ToString("HH:mm:ss")).Append("\"}");
                }
                json.Append("]}");
            }
            WriteJson(r.Stream, 200, json.ToString());
        }

        private static void AppendFile(StringBuilder json, SharedFile file)
        {
            json.Append("{\"id\":\"").Append(file.Id).Append("\",\"name\":\"").Append(Json(file.Name))
                .Append("\",\"size\":").Append(file.Size).Append(",\"time\":\"")
                .Append(file.Created.ToString("HH:mm:ss")).Append("\"}");
        }

        private static void Upload(Request r, bool local)
        {
            if (r.ContentLength < 0 || r.ContentLength > 2147483648L)
            {
                WriteJson(r.Stream, 413, "{\"error\":\"文件过大，首版最大支持 2 GB\"}");
                return;
            }
            string encodedName;
            if (!r.Headers.TryGetValue("X-File-Name", out encodedName) || String.IsNullOrWhiteSpace(encodedName))
            {
                WriteJson(r.Stream, 400, "{\"error\":\"缺少文件名\"}");
                return;
            }
            string name = SafeFileName(Uri.UnescapeDataString(encodedName));
            string finalPath = UniquePath(name);
            string tempPath = finalPath + ".uploading-" + Guid.NewGuid().ToString("N");
            try
            {
                using (FileStream output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.SequentialScan))
                    CopyExact(r.Stream, output, r.ContentLength);
                File.Move(tempPath, finalPath);
                SharedFile file = NewFile(finalPath);
                string share;
                bool shouldShare = local && r.Headers.TryGetValue("X-Share", out share) && share == "1";
                lock (Sync)
                {
                    if (shouldShare) SharedFiles[file.Id] = file;
                    else
                    {
                        ReceivedFiles.Insert(0, file);
                        if (ReceivedFiles.Count > 100) ReceivedFiles.RemoveAt(ReceivedFiles.Count - 1);
                    }
                }
                WriteJson(r.Stream, 200, "{\"ok\":true,\"name\":\"" + Json(file.Name) + "\",\"shared\":" + Bool(shouldShare) + "}");
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }
        }

        private static void Download(Request r)
        {
            string id = r.Path.Substring("/api/files/".Length);
            SharedFile file;
            lock (Sync) SharedFiles.TryGetValue(id, out file);
            if (file == null || !File.Exists(file.Path)) { WriteJson(r.Stream, 404, "{\"error\":\"文件已失效\"}"); return; }
            Dictionary<string, string> headers = new Dictionary<string, string>();
            headers["Content-Disposition"] = "attachment; filename*=UTF-8''" + Uri.EscapeDataString(file.Name);
            headers["Content-Length"] = file.Size.ToString();
            WriteHeaders(r.Stream, 200, "application/octet-stream", headers);
            using (FileStream input = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan))
                input.CopyTo(r.Stream, 1024 * 1024);
        }

        private static void RemoveShared(Request r, bool local)
        {
            if (!local) { WriteJson(r.Stream, 403, "{\"error\":\"仅电脑端可移除共享\"}"); return; }
            string id = r.Path.Substring("/api/files/".Length);
            lock (Sync) SharedFiles.Remove(id);
            WriteJson(r.Stream, 200, "{\"ok\":true}");
        }

        private static void AddText(Request r)
        {
            string text = ReadBodyText(r, 40000);
            if (text.Length > 10000) { WriteJson(r.Stream, 413, "{\"error\":\"文字不能超过 10000 字\"}"); return; }
            if (String.IsNullOrWhiteSpace(text)) { WriteJson(r.Stream, 400, "{\"error\":\"请输入文字\"}"); return; }
            lock (Sync)
            {
                Texts.Insert(0, new TextItem { Id = Guid.NewGuid().ToString("N"), Text = text, Created = DateTime.Now });
                if (Texts.Count > 20) Texts.RemoveAt(Texts.Count - 1);
            }
            WriteJson(r.Stream, 200, "{\"ok\":true}");
        }

        private static void OpenFolder(Request r, bool local)
        {
            if (!local) { WriteJson(r.Stream, 403, "{\"error\":\"仅电脑端可操作\"}"); return; }
            Process.Start("explorer.exe", ReceiveDirectory);
            WriteJson(r.Stream, 200, "{\"ok\":true}");
        }

        private static void ChooseFolder(Request r, bool local)
        {
            if (!local) { WriteJson(r.Stream, 403, "{\"error\":\"仅电脑端可更改接收目录\"}"); return; }
            string selected = null;
            Exception error = null;
            Thread dialogThread = new Thread(delegate()
            {
                try
                {
                    using (FolderBrowserDialog dialog = new FolderBrowserDialog())
                    {
                        dialog.Description = "选择手机文件的接收目录";
                        dialog.SelectedPath = ReceiveDirectory;
                        dialog.ShowNewFolderButton = true;
                        if (dialog.ShowDialog() == DialogResult.OK) selected = dialog.SelectedPath;
                    }
                }
                catch (Exception ex) { error = ex; }
            });
            dialogThread.SetApartmentState(ApartmentState.STA);
            dialogThread.Start();
            dialogThread.Join();
            if (error != null) throw error;
            if (String.IsNullOrEmpty(selected)) { WriteJson(r.Stream, 200, "{\"ok\":false,\"cancelled\":true}"); return; }
            Directory.CreateDirectory(selected);
            ReceiveDirectory = Path.GetFullPath(selected);
            SaveReceiveDirectory();
            WriteJson(r.Stream, 200, "{\"ok\":true,\"directory\":\"" + Json(ReceiveDirectory) + "\"}");
        }

        private static void Stop(Request r, bool local)
        {
            if (!local) { WriteJson(r.Stream, 403, "{\"error\":\"仅电脑端可停止服务\"}"); return; }
            WriteJson(r.Stream, 200, "{\"ok\":true}");
            ThreadPool.QueueUserWorkItem(delegate { Thread.Sleep(250); StopEvent.Set(); });
        }

        private static void WriteQr(Request r)
        {
            string url = "http://" + LanIp + ":" + Port + "/?token=" + AccessToken;
            try
            {
                string svg = QrCode.CreateSvg(url, 6);
                WriteBytes(r.Stream, 200, "image/svg+xml", Encoding.UTF8.GetBytes(svg), null);
            }
            catch (Exception ex) { WriteJson(r.Stream, 500, "{\"error\":\"" + Json(ex.Message) + "\"}"); }
        }

        private static string SessionId(Request r)
        {
            string sid;
            if (r.Headers.TryGetValue("X-Session", out sid)) return sid;
            if (r.Query.TryGetValue("sid", out sid)) return sid;
            return "";
        }

        private static bool ValidSession(string sid)
        {
            lock (Sync) return !String.IsNullOrEmpty(sid) && Sessions.ContainsKey(sid);
        }

        private static void TouchClient(Request r, string sid)
        {
            lock (Sync) Clients[IsLocal(r) ? "host" : (String.IsNullOrEmpty(sid) ? r.Remote.Address.ToString() : sid)] = DateTime.UtcNow;
        }

        private static void CleanClients()
        {
            List<string> stale = new List<string>();
            foreach (KeyValuePair<string, DateTime> item in Clients)
                if ((DateTime.UtcNow - item.Value).TotalSeconds > 8) stale.Add(item.Key);
            foreach (string key in stale) Clients.Remove(key);
        }

        private static bool IsLocal(Request r)
        {
            return IPAddress.IsLoopback(r.Remote.Address);
        }

        private static string ReadBodyText(Request r, int maxBytes)
        {
            if (r.ContentLength > maxBytes) throw new InvalidOperationException("请求内容过大");
            byte[] data = new byte[(int)r.ContentLength];
            int offset = 0;
            while (offset < data.Length)
            {
                int read = r.Stream.Read(data, offset, data.Length - offset);
                if (read <= 0) throw new EndOfStreamException();
                offset += read;
            }
            return Encoding.UTF8.GetString(data);
        }

        private static string FormValue(string form, string key)
        {
            foreach (string pair in form.Split('&'))
            {
                int index = pair.IndexOf('=');
                string name = Uri.UnescapeDataString(index >= 0 ? pair.Substring(0, index) : pair);
                if (name == key) return Uri.UnescapeDataString((index >= 0 ? pair.Substring(index + 1) : "").Replace("+", " "));
            }
            return "";
        }

        private static void CopyExact(Stream input, Stream output, long count)
        {
            byte[] buffer = new byte[1024 * 1024];
            while (count > 0)
            {
                int read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
                if (read <= 0) throw new EndOfStreamException("上传中断");
                output.Write(buffer, 0, read);
                count -= read;
            }
        }

        private static string SafeFileName(string name)
        {
            name = Path.GetFileName(name);
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            name = name.Trim().TrimEnd('.');
            return String.IsNullOrEmpty(name) ? "未命名文件" : name;
        }

        private static string UniquePath(string name)
        {
            string path = Path.Combine(ReceiveDirectory, name);
            if (!File.Exists(path)) return path;
            string stem = Path.GetFileNameWithoutExtension(name);
            string extension = Path.GetExtension(name);
            for (int i = 1; ; i++)
            {
                path = Path.Combine(ReceiveDirectory, stem + " (" + i + ")" + extension);
                if (!File.Exists(path)) return path;
            }
        }

        private static SharedFile NewFile(string path)
        {
            FileInfo info = new FileInfo(path);
            return new SharedFile { Id = Guid.NewGuid().ToString("N"), Name = info.Name, Path = info.FullName, Size = info.Length, Created = DateTime.Now };
        }

        private static string FindLanAddress()
        {
            List<NetworkInterface> networks = new List<NetworkInterface>(NetworkInterface.GetAllNetworkInterfaces());
            networks.Sort(delegate(NetworkInterface left, NetworkInterface right)
            {
                bool leftGateway = left.GetIPProperties().GatewayAddresses.Count > 0;
                bool rightGateway = right.GetIPProperties().GatewayAddresses.Count > 0;
                return rightGateway.CompareTo(leftGateway);
            });
            foreach (NetworkInterface network in networks)
            {
                if (network.OperationalStatus != OperationalStatus.Up || network.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (UnicastIPAddressInformation address in network.GetIPProperties().UnicastAddresses)
                {
                    if (address.Address.AddressFamily == AddressFamily.InterNetwork && !address.Address.ToString().StartsWith("169.254."))
                        return address.Address.ToString();
                }
            }
            return "127.0.0.1";
        }

        private static string LoadReceiveDirectory()
        {
            string fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "局域网快传");
            try
            {
                if (File.Exists(SettingsPath))
                {
                    string saved = File.ReadAllText(SettingsPath, Encoding.UTF8).Trim();
                    if (!String.IsNullOrEmpty(saved)) return Path.GetFullPath(saved);
                }
            }
            catch { }
            return fallback;
        }

        private static void SaveReceiveDirectory()
        {
            try
            {
                Directory.CreateDirectory(SettingsDirectory);
                File.WriteAllText(SettingsPath, ReceiveDirectory, Encoding.UTF8);
            }
            catch { }
        }

        private static string RandomCode()
        {
            byte[] bytes = new byte[4];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return (BitConverter.ToUInt32(bytes, 0) % 1000000).ToString("D6");
        }

        private static string RandomToken(int bytesCount)
        {
            byte[] bytes = new byte[bytesCount];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private static string ReadLine(Stream stream)
        {
            List<byte> bytes = new List<byte>();
            while (bytes.Count < 16384)
            {
                int value = stream.ReadByte();
                if (value < 0) break;
                if (value == 10) break;
                if (value != 13) bytes.Add((byte)value);
            }
            return Encoding.ASCII.GetString(bytes.ToArray());
        }

        private static void WriteResource(Stream stream, string name, string contentType)
        {
            using (Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            {
                if (resource == null) { WriteJson(stream, 404, "{\"error\":\"资源缺失\"}"); return; }
                byte[] data = new byte[resource.Length];
                resource.Read(data, 0, data.Length);
                WriteBytes(stream, 200, contentType, data, null);
            }
        }

        private static void WriteJson(Stream stream, int status, string json)
        {
            WriteBytes(stream, status, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json), null);
        }

        private static void WriteBytes(Stream stream, int status, string contentType, byte[] data, Dictionary<string, string> extraHeaders)
        {
            Dictionary<string, string> headers = extraHeaders ?? new Dictionary<string, string>();
            headers["Content-Length"] = data.Length.ToString();
            WriteHeaders(stream, status, contentType, headers);
            stream.Write(data, 0, data.Length);
        }

        private static void WriteHeaders(Stream stream, int status, string contentType, Dictionary<string, string> headers)
        {
            string reason = status == 200 ? "OK" : status == 400 ? "Bad Request" : status == 401 ? "Unauthorized" :
                status == 403 ? "Forbidden" : status == 404 ? "Not Found" : status == 413 ? "Payload Too Large" : "Internal Server Error";
            StringBuilder text = new StringBuilder();
            text.Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n");
            text.Append("Content-Type: ").Append(contentType).Append("\r\n");
            text.Append("Cache-Control: no-store\r\nConnection: close\r\n");
            foreach (KeyValuePair<string, string> header in headers) text.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
            text.Append("\r\n");
            byte[] data = Encoding.ASCII.GetBytes(text.ToString());
            stream.Write(data, 0, data.Length);
        }

        private static string Json(string value)
        {
            if (value == null) return "";
            StringBuilder result = new StringBuilder();
            foreach (char c in value)
            {
                switch (c)
                {
                    case '\\': result.Append("\\\\"); break;
                    case '"': result.Append("\\\""); break;
                    case '\n': result.Append("\\n"); break;
                    case '\r': result.Append("\\r"); break;
                    case '\t': result.Append("\\t"); break;
                    default:
                        if (c < 32) result.Append("\\u").Append(((int)c).ToString("x4"));
                        else result.Append(c);
                        break;
                }
            }
            return result.ToString();
        }

        private static string Bool(bool value) { return value ? "true" : "false"; }
    }

    internal static class QrCode
    {
        private const int Version = 5;
        private const int Size = 37;
        private const int DataCodewords = 108;
        private const int EccCodewords = 26;

        public static string CreateSvg(string text, int scale)
        {
            byte[] input = Encoding.UTF8.GetBytes(text);
            if (input.Length > 106) throw new InvalidOperationException("二维码地址过长");
            List<int> bits = new List<int>();
            AddBits(bits, 4, 4);
            AddBits(bits, input.Length, 8);
            foreach (byte b in input) AddBits(bits, b, 8);
            int capacity = DataCodewords * 8;
            for (int i = 0; i < 4 && bits.Count < capacity; i++) bits.Add(0);
            while (bits.Count % 8 != 0) bits.Add(0);
            List<byte> data = new List<byte>();
            for (int i = 0; i < bits.Count; i += 8)
            {
                int value = 0;
                for (int j = 0; j < 8; j++) value = (value << 1) | bits[i + j];
                data.Add((byte)value);
            }
            bool toggle = true;
            while (data.Count < DataCodewords) { data.Add(toggle ? (byte)0xEC : (byte)0x11); toggle = !toggle; }
            byte[] ecc = ReedSolomon(data.ToArray(), EccCodewords);
            List<byte> all = new List<byte>(data);
            all.AddRange(ecc);

            bool[,] modules = new bool[Size, Size];
            bool[,] function = new bool[Size, Size];
            DrawPatterns(modules, function);
            int bitIndex = 0;
            int direction = -1;
            for (int right = Size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right--;
                for (int vert = 0; vert < Size; vert++)
                {
                    int y = direction == -1 ? Size - 1 - vert : vert;
                    for (int j = 0; j < 2; j++)
                    {
                        int x = right - j;
                        if (function[x, y]) continue;
                        bool value = false;
                        if (bitIndex < all.Count * 8) value = ((all[bitIndex >> 3] >> (7 - (bitIndex & 7))) & 1) != 0;
                        if (((x + y) & 1) == 0) value = !value;
                        modules[x, y] = value;
                        bitIndex++;
                    }
                }
                direction = -direction;
            }
            DrawFormat(modules, function);
            return Svg(modules, scale);
        }

        private static void DrawPatterns(bool[,] modules, bool[,] function)
        {
            DrawFinder(modules, function, 3, 3);
            DrawFinder(modules, function, Size - 4, 3);
            DrawFinder(modules, function, 3, Size - 4);
            DrawAlignment(modules, function, 30, 30);
            for (int i = 0; i < Size; i++)
            {
                if (!function[6, i]) Set(modules, function, 6, i, i % 2 == 0);
                if (!function[i, 6]) Set(modules, function, i, 6, i % 2 == 0);
            }
            for (int i = 0; i < 9; i++)
            {
                if (i != 6) { Set(modules, function, 8, i, false); Set(modules, function, i, 8, false); }
            }
            for (int i = 0; i < 8; i++)
            {
                Set(modules, function, Size - 1 - i, 8, false);
                Set(modules, function, 8, Size - 1 - i, false);
            }
            Set(modules, function, 8, Size - 8, true);
        }

        private static void DrawFinder(bool[,] modules, bool[,] function, int cx, int cy)
        {
            for (int dy = -4; dy <= 4; dy++)
                for (int dx = -4; dx <= 4; dx++)
                {
                    int x = cx + dx, y = cy + dy;
                    if (x < 0 || y < 0 || x >= Size || y >= Size) continue;
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    Set(modules, function, x, y, dist != 2 && dist != 4);
                }
        }

        private static void DrawAlignment(bool[,] modules, bool[,] function, int cx, int cy)
        {
            for (int dy = -2; dy <= 2; dy++)
                for (int dx = -2; dx <= 2; dx++)
                    Set(modules, function, cx + dx, cy + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
        }

        private static void DrawFormat(bool[,] modules, bool[,] function)
        {
            int bits = 0x77C4;
            for (int i = 0; i <= 5; i++) Set(modules, function, 8, i, GetBit(bits, i));
            Set(modules, function, 8, 7, GetBit(bits, 6));
            Set(modules, function, 8, 8, GetBit(bits, 7));
            Set(modules, function, 7, 8, GetBit(bits, 8));
            for (int i = 9; i < 15; i++) Set(modules, function, 14 - i, 8, GetBit(bits, i));
            for (int i = 0; i < 8; i++) Set(modules, function, Size - 1 - i, 8, GetBit(bits, i));
            for (int i = 8; i < 15; i++) Set(modules, function, 8, Size - 15 + i, GetBit(bits, i));
            Set(modules, function, 8, Size - 8, true);
        }

        private static byte[] ReedSolomon(byte[] data, int degree)
        {
            byte[] divisor = new byte[degree];
            divisor[degree - 1] = 1;
            byte root = 1;
            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < degree; j++)
                {
                    divisor[j] = Multiply(divisor[j], root);
                    if (j + 1 < degree) divisor[j] ^= divisor[j + 1];
                }
                root = Multiply(root, 2);
            }
            byte[] result = new byte[degree];
            foreach (byte value in data)
            {
                byte factor = (byte)(value ^ result[0]);
                Array.Copy(result, 1, result, 0, degree - 1);
                result[degree - 1] = 0;
                for (int i = 0; i < degree; i++) result[i] ^= Multiply(divisor[i], factor);
            }
            return result;
        }

        private static byte Multiply(byte x, byte y)
        {
            int z = 0;
            for (int i = 7; i >= 0; i--)
            {
                z = (z << 1) ^ ((z >> 7) * 0x11D);
                z ^= ((y >> i) & 1) * x;
            }
            return (byte)z;
        }

        private static void AddBits(List<int> bits, int value, int count)
        {
            for (int i = count - 1; i >= 0; i--) bits.Add((value >> i) & 1);
        }

        private static void Set(bool[,] modules, bool[,] function, int x, int y, bool value)
        {
            modules[x, y] = value;
            function[x, y] = true;
        }

        private static bool GetBit(int value, int index) { return ((value >> index) & 1) != 0; }

        private static string Svg(bool[,] modules, int scale)
        {
            int border = 4;
            int full = (Size + border * 2) * scale;
            StringBuilder svg = new StringBuilder();
            svg.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 ").Append(full).Append(' ').Append(full)
                .Append("\" shape-rendering=\"crispEdges\"><rect width=\"100%\" height=\"100%\" fill=\"white\"/><path fill=\"#111827\" d=\"");
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                    if (modules[x, y]) svg.Append('M').Append((x + border) * scale).Append(' ').Append((y + border) * scale)
                        .Append('h').Append(scale).Append('v').Append(scale).Append("h-").Append(scale).Append("z");
            svg.Append("\"/></svg>");
            return svg.ToString();
        }
    }
}
