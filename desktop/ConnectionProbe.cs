using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace ClaudeSplit;

internal static class ConnectionProbe
{
    private const string Host = "cp.cloudflare.com";

    public static async Task<string> Trace(int port)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var tcp = new TcpClient();
        var records = new List<string>();
        string step = "Локальный TCP";
        var stopwatch = Stopwatch.StartNew();
        try {
            await tcp.ConnectAsync("127.0.0.1", port, limit.Token);
            records.Add($"Локальный TCP · 127.0.0.1:{port} · {stopwatch.ElapsedMilliseconds} мс");
            using var stream = tcp.GetStream();
            step = "HTTP CONNECT";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"CONNECT {Host}:443 HTTP/1.1\r\nHost: {Host}:443\r\n\r\n"), limit.Token);
            using (var headers = new StreamReader(stream, Encoding.ASCII, leaveOpen: true)) {
                string? response = await headers.ReadLineAsync(limit.Token);
                records.Add($"HTTP CONNECT · {response ?? "соединение закрыто"}");
                if (response?.Split(' ', 3).ElementAtOrDefault(1) != "200")
                    return string.Join(Environment.NewLine, records);
                while (await headers.ReadLineAsync(limit.Token) is { Length: > 0 }) { }
            }

            step = "Рукопожатие TLS";
            using var tls = new SslStream(stream, leaveInnerStreamOpen: true);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = Host }, limit.Token);
            records.Add($"TLS · {tls.SslProtocol} · {stopwatch.ElapsedMilliseconds} мс");
            step = "HTTPS GET";
            await tls.WriteAsync(Encoding.ASCII.GetBytes(
                $"GET /generate_204 HTTP/1.1\r\nHost: {Host}\r\nConnection: close\r\n\r\n"), limit.Token);
            using var body = new StreamReader(tls, Encoding.ASCII);
            records.Add($"HTTPS GET · {await body.ReadLineAsync(limit.Token) ?? "соединение закрыто"}");
        } catch (Exception ex) {
            string reason = ex is OperationCanceledException ? "истекло время ожидания (12 с)" : Describe(ex);
            records.Add($"{step} · {reason} · {stopwatch.ElapsedMilliseconds} мс");
        }
        return string.Join(Environment.NewLine, records);
    }

    private static string Describe(Exception error)
    {
        var descriptions = new List<string>();
        for (Exception? current = error; current is not null && descriptions.Count < 4; current = current.InnerException)
            descriptions.Add($"{current.GetType().Name}: {current.Message}");
        return string.Join(" → ", descriptions);
    }
}
