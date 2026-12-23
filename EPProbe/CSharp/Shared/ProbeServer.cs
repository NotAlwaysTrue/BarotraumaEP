using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace EPProbe;

/// <summary>
/// Minimal HTTP/1.1 server on 127.0.0.1 (TcpListener, no http.sys URL ACL needed). One request per connection.
/// Every request must carry the header X-Probe-Token.
/// </summary>
internal sealed class ProbeServer
{
    private const int MaxBodyBytes = 1 << 20;

    private readonly ProbePlugin plugin;
    private readonly string token;
    private TcpListener listener;
    private Thread acceptThread;
    private volatile bool running;
    private int activeRequests;

    public ProbeServer(ProbePlugin plugin, string token)
    {
        this.plugin = plugin;
        this.token = token;
    }

    public int Start(int preferredPort)
    {
        try
        {
            listener = new TcpListener(IPAddress.Loopback, preferredPort);
            listener.Start();
        }
        catch (SocketException)
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
        }
        running = true;
        acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = ProbeIdentity.Name + " HTTP" };
        acceptThread.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public void Stop()
    {
        running = false;
        try { listener?.Stop(); } catch (SocketException) { }
        acceptThread?.Join(2000);
        // Let in-flight requests finish so no thread keeps running plugin code after unload.
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref activeRequests) > 0 && wait.ElapsedMilliseconds < 3000) { Thread.Sleep(10); }
        listener = null;
        acceptThread = null;
    }

    private void AcceptLoop()
    {
        while (running)
        {
            TcpClient client;
            try { client = listener.AcceptTcpClient(); }
            catch (SocketException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (InvalidOperationException) { break; }
            Interlocked.Increment(ref activeRequests);
            Task.Run(() =>
            {
                try { Handle(client); }
                catch (Exception) { /* client went away */ }
                finally
                {
                    client.Dispose();
                    Interlocked.Decrement(ref activeRequests);
                }
            });
        }
    }

    private void Handle(TcpClient client)
    {
        client.ReceiveTimeout = 10000;
        client.SendTimeout = 10000;
        using NetworkStream stream = client.GetStream();

        // Request line + headers (ASCII), then body by Content-Length.
        string requestLine = ReadLine(stream);
        if (string.IsNullOrEmpty(requestLine)) { return; }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string line;
        while (!string.IsNullOrEmpty(line = ReadLine(stream)))
        {
            int colon = line.IndexOf(':');
            if (colon > 0) { headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim(); }
        }
        string[] parts = requestLine.Split(' ');
        if (parts.Length < 2) { Write(stream, 400, Error("bad request line")); return; }
        string method = parts[0].ToUpperInvariant();
        string target = parts[1];

        byte[] body = Array.Empty<byte>();
        if (headers.TryGetValue("Content-Length", out string lenText) && int.TryParse(lenText, out int len) && len > 0)
        {
            if (len > MaxBodyBytes) { Write(stream, 413, Error("body too large")); return; }
            body = new byte[len];
            int read = 0;
            while (read < len)
            {
                int n = stream.Read(body, read, len - read);
                if (n <= 0) { break; }
                read += n;
            }
        }

        if (!headers.TryGetValue("X-Probe-Token", out string given) || !CryptographicEquals(given, token))
        {
            Write(stream, 401, Error(@"missing or wrong X-Probe-Token (see " + ProbeIdentity.DataDirDisplay + @"\<side>.json)"));
            return;
        }

        string path = target;
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int q = target.IndexOf('?');
        if (q >= 0)
        {
            path = target.Substring(0, q);
            foreach (string pair in target.Substring(q + 1).Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                string k = Uri.UnescapeDataString(eq < 0 ? pair : pair.Substring(0, eq));
                string v = eq < 0 ? "" : Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' '));
                query[k] = v;
            }
        }

        var request = new Request(method, path.TrimEnd('/').ToLowerInvariant(), query, Encoding.UTF8.GetString(body));
        int status;
        JsonNode response;
        try
        {
            (status, response) = Routes.Handle(plugin, request);
        }
        catch (TimeoutException e)
        {
            (status, response) = (504, Error(e.Message));
        }
        catch (Exception e)
        {
            (status, response) = (500, Error(e.ToString()));
        }
        Write(stream, status, response);
    }

    internal static JsonObject Error(string message) => new JsonObject { ["ok"] = false, ["error"] = message };

    private static bool CryptographicEquals(string a, string b)
    {
        byte[] x = Encoding.UTF8.GetBytes(a ?? "");
        byte[] y = Encoding.UTF8.GetBytes(b ?? "");
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(x, y);
    }

    private static string ReadLine(Stream stream)
    {
        var sb = new StringBuilder();
        while (true)
        {
            int b = stream.ReadByte();
            if (b < 0) { return sb.Length == 0 ? null : sb.ToString(); }
            if (b == '\n') { break; }
            if (b != '\r') { sb.Append((char)b); }
            if (sb.Length > 16384) { throw new IOException("header line too long"); }
        }
        return sb.ToString();
    }

    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = true, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };

    private static void Write(Stream stream, int status, JsonNode body)
    {
        byte[] payload;
        try
        {
            payload = Encoding.UTF8.GetBytes(body?.ToJsonString(JsonOptions) ?? "null");
        }
        catch (Exception e)
        {
            status = 500;
            payload = Encoding.UTF8.GetBytes(Error("response serialization failed: " + e).ToJsonString(JsonOptions));
        }
        string reason = status switch { 200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 404 => "Not Found", 413 => "Payload Too Large", 504 => "Gateway Timeout", _ => "Error" };
        string head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
        byte[] headBytes = Encoding.ASCII.GetBytes(head);
        stream.Write(headBytes, 0, headBytes.Length);
        stream.Write(payload, 0, payload.Length);
        stream.Flush();
    }
}

internal sealed record Request(string Method, string Path, Dictionary<string, string> Query, string Body)
{
    public string Get(string key, string fallback = null) => Query.TryGetValue(key, out string v) ? v : fallback;
    public int GetInt(string key, int fallback) => Query.TryGetValue(key, out string v) && int.TryParse(v, out int i) ? i : fallback;
    public long GetLong(string key, long fallback) => Query.TryGetValue(key, out string v) && long.TryParse(v, out long i) ? i : fallback;
    public bool GetBool(string key) => Query.TryGetValue(key, out string v) && (v == "" || v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
}
