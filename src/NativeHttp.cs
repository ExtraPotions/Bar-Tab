using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace BarTab;

internal sealed record NativeHttpResponse(int StatusCode, string Body, bool TimedOut, bool NetworkError, byte[]? Bytes = null)
{
    public bool IsSuccess => !TimedOut && !NetworkError && StatusCode >= 200 && StatusCode < 300;
}

// Lightweight native Windows HTTP + WebSocket client over winhttp.dll.
// Avoids bundling managed SocketsHttpHandler/SslStream/ClientWebSocket into the Native AOT binary.
internal static class NativeHttp
{
    private const uint WINHTTP_ACCESS_TYPE_NO_PROXY = 1;
    private const uint WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY = 4;
    private const uint WINHTTP_FLAG_SECURE = 0x00800000;
    private const uint WINHTTP_ADDREQ_FLAG_ADD = 0x20000000;
    private const uint WINHTTP_ADDREQ_FLAG_REPLACE = 0x80000000;
    private const uint WINHTTP_QUERY_STATUS_CODE = 19;
    private const uint WINHTTP_QUERY_FLAG_NUMBER = 0x20000000;
    private const uint WINHTTP_OPTION_REDIRECT_POLICY = 88;
    private const uint WINHTTP_OPTION_REDIRECT_POLICY_NEVER = 0;
    private const uint WINHTTP_OPTION_UPGRADE_TO_WEB_SOCKET = 114;
    private const uint WINHTTP_OPTION_WEB_SOCKET_CLOSE_TIMEOUT = 115;
    private const int ERROR_WINHTTP_TIMEOUT = 12002;

    private const int WINHTTP_WEB_SOCKET_UTF8_MESSAGE_BUFFER_TYPE = 2;
    private const int WINHTTP_WEB_SOCKET_UTF8_FRAGMENT_BUFFER_TYPE = 3;
    private const int WINHTTP_WEB_SOCKET_CLOSE_BUFFER_TYPE = 4;
    private const ushort WINHTTP_WEB_SOCKET_SUCCESS_CLOSE_STATUS = 1000;

    public static Task<NativeHttpResponse> SendAsync(
        string method,
        string url,
        string? bearerToken = null,
        string? bodyJson = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null,
        int timeoutMs = 15000,
        CancellationToken ct = default)
    {
        return Task.Run(() => SendSync(method, url, bearerToken, bodyJson, extraHeaders, timeoutMs, ct), ct);
    }

    // Downloads a binary file over HTTPS, following redirects, up to maxBytes.
    public static Task<NativeHttpResponse> GetBytesAsync(string url, int maxBytes, int timeoutMs = 60000, CancellationToken ct = default)
    {
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(new NativeHttpResponse(0, "", false, true));
        return Task.Run(() => SendSync("GET", url, null, null, null, timeoutMs, ct, maxBytes), ct);
    }

    // A call to this PC (T3 Code, with its token) never goes through a proxy.
    private static IntPtr OpenSession(string host) => WinHttpOpen($"BarTab/{UpdateChecker.CurrentVersionString}",
        host == "127.0.0.1" ? WINHTTP_ACCESS_TYPE_NO_PROXY : WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, null, null, 0);

    private static NativeHttpResponse SendSync(
        string method,
        string url,
        string? bearerToken,
        string? bodyJson,
        IReadOnlyDictionary<string, string>? extraHeaders,
        int timeoutMs,
        CancellationToken ct,
        int binaryMaxBytes = 0)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return new NativeHttpResponse(0, "", false, true);

        bool https = string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase);
        IntPtr session = IntPtr.Zero, connect = IntPtr.Zero, request = IntPtr.Zero;
        try
        {
            session = OpenSession(uri.Host);
            if (session == IntPtr.Zero) return new NativeHttpResponse(0, "", false, true);

            WinHttpSetTimeouts(session, timeoutMs, timeoutMs, timeoutMs, timeoutMs);

            connect = WinHttpConnect(session, uri.Host, (ushort)uri.Port, 0);
            if (connect == IntPtr.Zero) return new NativeHttpResponse(0, "", false, true);

            uint flags = https ? WINHTTP_FLAG_SECURE : 0;
            request = WinHttpOpenRequest(connect, method, uri.PathAndQuery, null, null, IntPtr.Zero, flags);
            if (request == IntPtr.Zero) return new NativeHttpResponse(0, "", false, true);

            using var reg = ct.Register(() =>
            {
                try { if (request != IntPtr.Zero) WinHttpCloseHandle(request); } catch { }
            });

            // Windows sends our own headers on to wherever a redirect points, but a key belongs to one host only.
            uint never = WINHTTP_OPTION_REDIRECT_POLICY_NEVER;
            if (!string.IsNullOrEmpty(bearerToken) && !WinHttpSetOption(request, WINHTTP_OPTION_REDIRECT_POLICY, ref never, sizeof(uint)))
                return new NativeHttpResponse(0, "", false, true);

            var hdrs = new StringBuilder();
            hdrs.Append("Accept: application/json\r\n");
            if (!string.IsNullOrEmpty(bearerToken))
                hdrs.Append("Authorization: Bearer ").Append(bearerToken).Append("\r\n");
            if (bodyJson is not null)
                hdrs.Append("Content-Type: application/json\r\n");
            if (extraHeaders is not null)
            {
                foreach (var (k, v) in extraHeaders)
                    hdrs.Append(k).Append(": ").Append(v).Append("\r\n");
            }
            string hdrStr = hdrs.ToString();
            WinHttpAddRequestHeaders(request, hdrStr, (uint)hdrStr.Length, WINHTTP_ADDREQ_FLAG_ADD | WINHTTP_ADDREQ_FLAG_REPLACE);

            byte[]? payload = bodyJson is not null ? Encoding.UTF8.GetBytes(bodyJson) : null;
            uint payloadLen = (uint)(payload?.Length ?? 0);

            if (!WinHttpSendRequest(request, null, 0, payload, payloadLen, payloadLen, IntPtr.Zero))
            {
                int err = Marshal.GetLastPInvokeError();
                return new NativeHttpResponse(0, "", err == ERROR_WINHTTP_TIMEOUT, err != ERROR_WINHTTP_TIMEOUT);
            }

            if (!WinHttpReceiveResponse(request, IntPtr.Zero))
            {
                int err = Marshal.GetLastPInvokeError();
                return new NativeHttpResponse(0, "", err == ERROR_WINHTTP_TIMEOUT, err != ERROR_WINHTTP_TIMEOUT);
            }

            uint statusCode = 0, statusSize = sizeof(uint), idx = 0;
            WinHttpQueryHeaders(request, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER, null,
                ref statusCode, ref statusSize, ref idx);

            using var ms = new MemoryStream();
            var buf = new byte[8192];
            while (!ct.IsCancellationRequested)
            {
                if (!WinHttpQueryDataAvailable(request, out uint avail) || avail == 0)
                    break;
                uint toRead = (uint)Math.Min(buf.Length, avail);
                if (!WinHttpReadData(request, buf, toRead, out uint read) || read == 0)
                    break;
                ms.Write(buf, 0, (int)read);
                if (binaryMaxBytes > 0 && ms.Length > binaryMaxBytes)
                    return new NativeHttpResponse((int)statusCode, "", false, true);
            }

            if (binaryMaxBytes > 0)
                return new NativeHttpResponse((int)statusCode, "", false, ct.IsCancellationRequested, ms.ToArray());
            string body = Encoding.UTF8.GetString(ms.ToArray());
            return new NativeHttpResponse((int)statusCode, body, false, false);
        }
        catch (OperationCanceledException)
        {
            return new NativeHttpResponse(0, "", false, false);
        }
        finally
        {
            if (request != IntPtr.Zero) WinHttpCloseHandle(request);
            if (connect != IntPtr.Zero) WinHttpCloseHandle(connect);
            if (session != IntPtr.Zero) WinHttpCloseHandle(session);
        }
    }

    internal sealed class NativeWebSocket : IDisposable
    {
        private IntPtr _session, _connect, _ws;
        private bool _disposed;

        public static NativeWebSocket? Connect(string host, int port, string pathAndQuery, bool secure, int timeoutMs)
        {
            IntPtr session = IntPtr.Zero, connect = IntPtr.Zero, request = IntPtr.Zero, ws = IntPtr.Zero;
            try
            {
                session = OpenSession(host);
                if (session == IntPtr.Zero) return null;
                WinHttpSetTimeouts(session, timeoutMs, timeoutMs, timeoutMs, timeoutMs);

                connect = WinHttpConnect(session, host, (ushort)port, 0);
                if (connect == IntPtr.Zero) return null;

                request = WinHttpOpenRequest(connect, "GET", pathAndQuery, null, null, IntPtr.Zero, secure ? WINHTTP_FLAG_SECURE : 0);
                if (request == IntPtr.Zero) return null;

                if (!WinHttpSetOption(request, WINHTTP_OPTION_UPGRADE_TO_WEB_SOCKET, IntPtr.Zero, 0))
                    return null;
                if (!WinHttpSendRequest(request, null, 0, null, 0, 0, IntPtr.Zero))
                    return null;
                if (!WinHttpReceiveResponse(request, IntPtr.Zero))
                    return null;

                ws = WinHttpWebSocketCompleteUpgrade(request, IntPtr.Zero);
                WinHttpCloseHandle(request);
                request = IntPtr.Zero;
                if (ws == IntPtr.Zero) return null;

                // Close waits for the server's goodbye. A hanging one would hold it, and whoever called it, for 10 seconds.
                uint closeMs = 500;
                WinHttpSetOption(ws, WINHTTP_OPTION_WEB_SOCKET_CLOSE_TIMEOUT, ref closeMs, sizeof(uint));

                var sock = new NativeWebSocket { _session = session, _connect = connect, _ws = ws };
                session = connect = ws = IntPtr.Zero;
                return sock;
            }
            finally
            {
                if (ws != IntPtr.Zero) WinHttpCloseHandle(ws);
                if (request != IntPtr.Zero) WinHttpCloseHandle(request);
                if (connect != IntPtr.Zero) WinHttpCloseHandle(connect);
                if (session != IntPtr.Zero) WinHttpCloseHandle(session);
            }
        }

        public bool SendText(string text)
        {
            if (_disposed || _ws == IntPtr.Zero) return false;
            byte[] data = Encoding.UTF8.GetBytes(text);
            return WinHttpWebSocketSend(_ws, WINHTTP_WEB_SOCKET_UTF8_MESSAGE_BUFFER_TYPE, data, (uint)data.Length) == 0;
        }

        public string? ReceiveText()
        {
            if (_disposed || _ws == IntPtr.Zero) return null;
            using var ms = new MemoryStream();
            var buf = new byte[16384];
            while (true)
            {
                uint err = WinHttpWebSocketReceive(_ws, buf, (uint)buf.Length, out uint read, out int bufType);
                if (err != 0 || bufType == WINHTTP_WEB_SOCKET_CLOSE_BUFFER_TYPE) return null;
                if (read > 0) ms.Write(buf, 0, (int)read);
                if (bufType != WINHTTP_WEB_SOCKET_UTF8_FRAGMENT_BUFFER_TYPE) break;
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        public void Close()
        {
            if (_ws != IntPtr.Zero)
                try { WinHttpWebSocketClose(_ws, WINHTTP_WEB_SOCKET_SUCCESS_CLOSE_STATUS, IntPtr.Zero, 0); } catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Close();
            if (_ws != IntPtr.Zero) { WinHttpCloseHandle(_ws); _ws = IntPtr.Zero; }
            if (_connect != IntPtr.Zero) { WinHttpCloseHandle(_connect); _connect = IntPtr.Zero; }
            if (_session != IntPtr.Zero) { WinHttpCloseHandle(_session); _session = IntPtr.Zero; }
        }
    }

    [DllImport("winhttp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr WinHttpOpen(string agent, uint accessType, string? proxy, string? proxyBypass, uint flags);

    [DllImport("winhttp.dll", SetLastError = true)]
    private static extern bool WinHttpSetTimeouts(IntPtr session, int resolveMs, int connectMs, int sendMs, int receiveMs);

    [DllImport("winhttp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr WinHttpConnect(IntPtr session, string serverName, ushort serverPort, uint reserved);

    [DllImport("winhttp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr WinHttpOpenRequest(IntPtr connect, string verb, string objectName, string? version,
        string? referrer, IntPtr acceptTypes, uint flags);

    [DllImport("winhttp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WinHttpAddRequestHeaders(IntPtr request, string headers, uint headersLength, uint modifiers);

    [DllImport("winhttp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WinHttpSendRequest(IntPtr request, string? headers, uint headersLength,
        byte[]? optional, uint optionalLength, uint totalLength, IntPtr context);

    [DllImport("winhttp.dll", SetLastError = true)]
    private static extern bool WinHttpReceiveResponse(IntPtr request, IntPtr reserved);

    [DllImport("winhttp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WinHttpQueryHeaders(IntPtr request, uint infoLevel, string? name,
        ref uint buffer, ref uint bufferLength, ref uint index);

    [DllImport("winhttp.dll", SetLastError = true)]
    private static extern bool WinHttpQueryDataAvailable(IntPtr request, out uint bytesAvailable);

    [DllImport("winhttp.dll", SetLastError = true)]
    private static extern bool WinHttpReadData(IntPtr request, byte[] buffer, uint bytesToRead, out uint bytesRead);

    [DllImport("winhttp.dll", SetLastError = true)]
    private static extern bool WinHttpSetOption(IntPtr handle, uint option, IntPtr buffer, uint bufferLength);

    [DllImport("winhttp.dll", SetLastError = true)]
    private static extern bool WinHttpSetOption(IntPtr handle, uint option, ref uint value, uint length);

    [DllImport("winhttp.dll", SetLastError = true)]
    private static extern IntPtr WinHttpWebSocketCompleteUpgrade(IntPtr request, IntPtr context);

    [DllImport("winhttp.dll")]
    private static extern uint WinHttpWebSocketSend(IntPtr ws, int bufferType, byte[] data, uint dataLength);

    [DllImport("winhttp.dll")]
    private static extern uint WinHttpWebSocketReceive(IntPtr ws, byte[] buffer, uint bufferLength, out uint bytesRead, out int bufferType);

    [DllImport("winhttp.dll")]
    private static extern uint WinHttpWebSocketClose(IntPtr ws, ushort status, IntPtr reason, uint reasonLength);

    [DllImport("winhttp.dll", SetLastError = true)]
    private static extern bool WinHttpCloseHandle(IntPtr handle);
}
