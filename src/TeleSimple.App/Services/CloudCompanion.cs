using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TeleSimple.Services;

// Connections last only for the dialog. No queue payloads or credentials on the command line.
internal sealed class CloudCompanion : IDisposable
{
    private static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string Config = Path.Combine(Local, "TeleSimpleCompanion");
    public static bool Available => File.Exists(Path.Combine(AppContext.BaseDirectory, "companion.experimental"));
    private readonly Process _tunnel;
    private readonly int _port;
    private readonly byte[] _pin;
    private readonly byte[] _token;
    private readonly CancellationTokenSource _stop = new();

    public CloudCompanion()
    {
        var config = JsonNode.Parse(File.ReadAllText(Path.Combine(Config, "endpoint.json")))!;
        _pin = Convert.FromHexString(config["pin"]!.GetValue<string>());
        _token = ProtectedData.Unprotect(File.ReadAllBytes(Path.Combine(Config, "access.bin")), null, DataProtectionScope.CurrentUser);
        var sdk = Path.Combine(Local, "Google", "Cloud SDK", "google-cloud-sdk");
        var start = new ProcessStartInfo(Path.Combine(sdk, "platform", "bundledpython", "python.exe"))
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true
        };
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            _port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        string Field(string key)
        {
            var value = config[key]!.GetValue<string>();
            if (!Regex.IsMatch(value, @"^[a-z][a-z0-9-]{1,62}$")) throw new InvalidDataException();
            return value;
        }
        foreach (var arg in new[] { Path.Combine(sdk, "lib", "gcloud.py"), "compute", "start-iap-tunnel",
            Field("instance"), "8443", "--zone=" + Field("zone"), "--project=" + Field("project"),
            "--local-host-port=127.0.0.1:" + _port, "--iap-tunnel-disable-connection-check", "--quiet" })
            start.ArgumentList.Add(arg);
        _tunnel = Process.Start(start) ?? throw new IOException("Could not start Google Cloud CLI.");
        _tunnel.BeginOutputReadLine();
        _tunnel.BeginErrorReadLine();
    }

    public async Task<JsonNode> CallAsync(string op, string owner = "", string chat = "", string id = "", long due = 0, string text = "")
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var tcp = new TcpClient(AddressFamily.InterNetwork);
        while (true)
        {
            if (_tunnel.HasExited) throw new IOException("Google Cloud connection closed.");
            try { await tcp.ConnectAsync(IPAddress.Loopback, _port, ct); break; }
            catch (SocketException) { await Task.Delay(200, ct); }
        }
        using var tls = new SslStream(tcp.GetStream(), false, (_, cert, _, _) =>
            cert != null && CryptographicOperations.FixedTimeEquals(cert.GetCertHash(HashAlgorithmName.SHA256), _pin));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "telesimple-companion", EnabledSslProtocols = SslProtocols.Tls13
        }, ct);
        var payload = JsonSerializer.Serialize(new { op, owner, chat, id, due, text, token = Convert.ToBase64String(_token) });
        await tls.WriteAsync(Encoding.UTF8.GetBytes(payload + "\n"), ct);
        using var reader = new StreamReader(tls, Encoding.UTF8);
        var response = JsonNode.Parse(await reader.ReadLineAsync(ct) ?? throw new IOException())!;
        if (response["error"] is { } error) throw new CompanionException(error.ToString());
        return response;
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { if (!_tunnel.HasExited) _tunnel.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        _tunnel.Dispose();
        CryptographicOperations.ZeroMemory(_token);
        _stop.Dispose();
    }
}

internal sealed class CompanionException(string message) : Exception(message);
