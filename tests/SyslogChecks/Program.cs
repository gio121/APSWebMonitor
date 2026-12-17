using ApsMonitor.Services;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

var entries = SyslogParser.Parse("Dec  7 10:37:22 aps.local (dhcpcd)[290]: Failed: missing executable\r\nDec 17 10:37:22 aps.local kernel: usb error -71\n  continuation\n\n");
Check(entries.Count == 4, "Keep every line, including continuations and blank lines.");
Check(entries[0].Timestamp == "Dec  7 10:37:22", "Do not invent a year.");
Check(entries[0].Host == "aps.local" && entries[0].Process == "(dhcpcd)" && entries[0].Pid == "290", "Parse host, process and PID.");
Check(entries[0].Message == "Failed: missing executable", "Keep colons in the message.");
Check(entries[1].Process == "kernel" && entries[1].Pid == "", "PID is optional.");
Check(entries[2].Message == "  continuation" && entries[3].RawLine == "", "Preserve unstructured lines.");
Check(SyslogParser.Parse("").Count == 0, "Empty file.");
if (args.Length > 0)
{
    var lines = File.ReadAllLines(args[0]);
    var actual = SyslogParser.Parse(File.ReadAllText(args[0]));
    Check(actual.Count == lines.Length, "No lost lines in sample.");
    Check(actual.Select(e => e.RawLine).SequenceEqual(lines), "Preserve source order and content.");
    Check(actual[0].Process == "systemd-resolved" && actual[0].Pid == "206", "First sample record.");
    Check(actual.Any(e => e.Process == "ECNManager"), "Read application logs.");
    Console.WriteLine($"Sample: {actual.Count} lines; {actual.Count(e => e.Process.Length == 0)} unstructured lines retained.");
}
var iso = SyslogParser.Parse("<14>2026-06-30T23:59:59.123+02:00 aps.local ControlManager[308]: Ready, waiting")[0];
Check(iso.Date == new DateTime(2026, 6, 30) && iso.Process == "ControlManager" && iso.Pid == "308", "ISO priority and source date.");
Check(iso.Timestamp.EndsWith("+02:00") && iso.Message == "Ready, waiting", "Keep timezone and message.");
var csv = SyslogParser.Parse("2026-06-30,10:20:30,42,\"Message, with \"\"quotes\"\"\"")[0];
Check(SyslogParser.Parse("Date,Time,Code,Description\n2026-06-30,10:20:30,42,Ready").Count == 1, "Skip legacy CSV header only.");
var exported = SyslogParser.Parse("Fecha y hora,Equipo,Proceso,PID,Mensaje\n\"Dec 17 10:37:22\",\"aps.local\",\"kernel\",\"\",\"Message, details\"")[0];
Check(exported.Host == "aps.local" && exported.Process == "kernel" && exported.Message == "Message, details", "Reopen exported CSV.");
Check(csv.Process == "42" && csv.Message == "Message, with \"quotes\"", "Legacy CSV quoting.");
Check(SyslogParser.Parse("2026-06-30 10:20:30 42 Message with spaces")[0].Message == "Message with spaces", "Legacy whitespace format.");
Check(SyslogParser.MatchesDateRange(iso, iso.Date, iso.Date), "Inclusive date boundaries.");
Check(!SyslogParser.MatchesDateRange(iso, new DateTime(2026, 7, 1), null), "Exclude out-of-range dates.");
Check(SyslogParser.MatchesDateRange(entries[0], new DateTime(2026, 7, 1), null), "Keep entries without full dates like frmLog.");

// Verify PTE binary frame stream parser (single, fragmented, concatenated, resync)
{
    static byte[] MakePte(byte dest, byte src, byte type, params byte[] payload)
    {
        int len = 7 + payload.Length;
        var frame = new byte[len];
        frame[0] = 0xAA;
        frame[1] = (byte)(len & 0xFF);
        frame[2] = (byte)((len >> 8) & 0xFF);
        frame[3] = dest;
        frame[4] = src;
        frame[5] = type;
        payload.CopyTo(frame, 6);
        frame[len - 1] = PteFrameStreamParser.ComputeChecksum(frame.AsSpan(0, len - 1));
        return frame;
    }

    var f1 = MakePte(0x01, 0x02, 0x10); // min 7 bytes
    var f2 = MakePte(0x03, 0x04, 0x20, 0xDE, 0xAD, 0xBE, 0xEF);
    Check(PteFrameStreamParser.IsValidFrame(f1) && PteFrameStreamParser.IsValidFrame(f2), "Valid PTE frames");

    var parser = new PteFrameStreamParser();
    var outFrames = new List<byte[]>();

    // Byte-by-byte fragmented feed
    foreach (var b in f1)
        parser.Feed(new[] { b }, outFrames);
    Check(outFrames.Count == 1 && outFrames[0].SequenceEqual(f1), "Reassemble 1-byte fragmented PTE frame");

    // Garbage + bad checksum + concatenated frames
    outFrames.Clear();
    var badChecksum = (byte[])f1.Clone();
    badChecksum[^1] ^= 0xFF;
    var streamChunk = new byte[] { 0x00, 0x55, 0xAA, 0x03, 0x00 } // garbage + invalid len (<7)
        .Concat(badChecksum)
        .Concat(f1)
        .Concat(f2)
        .ToArray();
    parser.Feed(streamChunk, outFrames);
    Check(outFrames.Count == 2 && outFrames[0].SequenceEqual(f1) && outFrames[1].SequenceEqual(f2),
        "Resync past garbage/bad checksum and extract concatenated PTE frames");
    Console.WriteLine("PTE binary frame stream parser checks passed.");
}

// Verify Ed25519 PEM + Encrypted PKCS#8 Key loading if APSComms Credentials directory is accessible
const string wslCredsDir = @"\\wsl.localhost\Ubuntu-24.04\home\build\APSComms\Credentials";
if (Directory.Exists(wslCredsDir))
{
    var tls = new TlsSecurityService();
    tls.LoadRootCa(File.ReadAllBytes(Path.Combine(wslCredsDir, "sepsa_aps_rootCA.pem")), "sepsa_aps_rootCA.pem");
    Check(tls.HasRootCa && tls.RootCaSubject.Contains("SepsaMedha"), "Load Ed25519 Root CA");

    tls.LoadClientCertificatePem(
        File.ReadAllBytes(Path.Combine(wslCredsDir, "sepsa_aps_log_reader.pem")),
        File.ReadAllBytes(Path.Combine(wslCredsDir, "sepsa_aps_log_reader.key")),
        "sepsaEDP",
        "sepsa_aps_log_reader.pem + sepsa_aps_log_reader.key");
    Check(tls.HasClientCertificate && tls.ClientKeyAlgorithm == "Ed25519" && tls.ClientCertSubject.Contains("APS Log Reader"),
        "Load Ed25519 Log Reader PEM + Encrypted Key");

    tls.LoadClientCertificatePem(
        File.ReadAllBytes(Path.Combine(wslCredsDir, "sepsa_aps_supertool.pem")),
        File.ReadAllBytes(Path.Combine(wslCredsDir, "sepsa_aps_supertool.key")),
        "sepsaEDP",
        "sepsa_aps_supertool.pem + sepsa_aps_supertool.key");
    Check(tls.HasClientCertificate && tls.ClientKeyAlgorithm == "Ed25519" && tls.ClientCertSubject.Contains("APS Supertool"),
        "Load Ed25519 Supertool PEM + Encrypted Key");

    tls.LoadClientCertificatePem(
        File.ReadAllBytes(Path.Combine(wslCredsDir, "sepsa_aps_monitor.pem")),
        File.ReadAllBytes(Path.Combine(wslCredsDir, "sepsa_aps_monitor.key")),
        "sepsaEDP",
        "sepsa_aps_monitor.pem + sepsa_aps_monitor.key");
    Check(tls.HasClientCertificate && tls.ClientKeyAlgorithm == "Ed25519" && tls.ClientCertSubject.Contains("APS Monitor"),
        "Load Ed25519 Monitor PEM + Encrypted Key");

    // Test real OpenSSL 3 TLS 1.3 mTLS handshake with Ed25519 server & client certificates
    var psi = new System.Diagnostics.ProcessStartInfo("wsl",
        "-d Ubuntu-24.04 -e openssl s_server -accept 0.0.0.0:18443 -tls1_3 -Verify 1 " +
        "-CAfile /home/build/APSComms/Credentials/sepsa_aps_rootCA.pem " +
        "-cert /home/build/APSComms/Credentials/sepsa_aps_comms_system.pem " +
        "-key /home/build/APSComms/Credentials/sepsa_aps_comms_system.key " +
        "-pass pass:sepsaEDP -www -naccept 1")
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false
    };
    using var sServer = System.Diagnostics.Process.Start(psi)!;
    while (true)
    {
        var line = await sServer.StandardOutput.ReadLineAsync();
        if (line == null || line.Contains("ACCEPT"))
            break;
    }
    try
    {
        tls.AllowUntrustedServerCertificate = false;
        using var httpClient = tls.CreateHttpClient(TimeSpan.FromSeconds(5));
        using var resp = await httpClient.GetAsync("https://127.0.0.1:18443/");
        var body = await resp.Content.ReadAsStringAsync();
        Check(resp.IsSuccessStatusCode && body.Contains("TLSv1.3"), "OpenSSL 3 TLS 1.3 Ed25519 mTLS handshake over HTTPS");
        Console.WriteLine("OpenSSL 3 TLS 1.3 Ed25519 mTLS handshake succeeded!");
    }
    finally
    {
        try { if (!sServer.HasExited) sServer.Kill(); } catch { }
    }

    // Test real TCP + mTLS 1.3 raw binary PTE exchange (MonitorGateway protocol) with fragmented reply & persistent reuse
    const string pyScript = """
import socket, ssl
ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
ctx.minimum_version = ssl.TLSVersion.TLSv1_3
ctx.verify_mode = ssl.CERT_REQUIRED
ctx.load_verify_locations('/home/build/APSComms/Credentials/sepsa_aps_rootCA.pem')
ctx.load_cert_chain('/home/build/APSComms/Credentials/sepsa_aps_comms_system.pem', '/home/build/APSComms/Credentials/sepsa_aps_comms_system.key', 'sepsaEDP')
srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
srv.bind(('0.0.0.0', 18444))
srv.listen(2)
print('READY', flush=True)
conn, _ = srv.accept()
s = ctx.wrap_socket(conn, server_side=True)
cn = dict(x[0] for x in s.getpeercert()['subject'])['commonName']
assert cn == 'APS Monitor', f'Unexpected CN: {cn}'
for _ in range(2):
    req = s.recv(4096)
    assert req and req[0] == 0xAA
    payload = bytes([0xCA, 0xFE, req[5]])
    ln = 7 + len(payload)
    rep = bytearray([0xAA, ln & 0xFF, (ln >> 8) & 0xFF, req[4], req[3], req[5]]) + payload
    rep.append(sum(rep) & 0xFF)
    s.sendall(rep[:4])
    s.sendall(rep[4:])
s.close()
srv.close()
""";

    var pyPsi = new System.Diagnostics.ProcessStartInfo("wsl")
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false
    };
    pyPsi.ArgumentList.Add("-d");
    pyPsi.ArgumentList.Add("Ubuntu-24.04");
    pyPsi.ArgumentList.Add("-e");
    pyPsi.ArgumentList.Add("python3");
    pyPsi.ArgumentList.Add("-c");
    pyPsi.ArgumentList.Add(pyScript.Replace("\r\n", "\n"));
    using var pteServer = System.Diagnostics.Process.Start(pyPsi)!;
    while (true)
    {
        var line = await pteServer.StandardOutput.ReadLineAsync();
        if (line == null)
        {
            var err = await pteServer.StandardError.ReadToEndAsync();
            throw new Exception($"WSL Python TLS 1.3 PTE test server failed to start: {err}");
        }
        if (line.Contains("READY"))
            break;
    }
    try
    {
        tls.MonitorGatewayTlsPort = 18444;
        tls.AllowUntrustedServerCertificate = false;
        using var pteCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        var req1 = new byte[] { 0xAA, 0x08, 0x00, 0x01, 0x02, 0x33, 0x99, 0x00 };
        req1[^1] = PteFrameStreamParser.ComputeChecksum(req1.AsSpan(0, req1.Length - 1));
        var res1 = await tls.SendSepsaFrameOverTlsAsync("127.0.0.1", req1, pteCts.Token);
        Check(res1.IsSuccess && res1.Payload is { Length: 10 } r1 && r1[0] == 0xAA && r1[6] == 0xCA && r1[7] == 0xFE && r1[8] == 0x33,
            $"TCP mTLS 1.3 PTE exchange #1 failed: {res1.Error}");

        var req2 = new byte[] { 0xAA, 0x07, 0x00, 0x01, 0x02, 0x44, 0x00 };
        req2[^1] = PteFrameStreamParser.ComputeChecksum(req2.AsSpan(0, req2.Length - 1));
        var res2 = await tls.SendSepsaFrameOverTlsAsync("127.0.0.1", req2, pteCts.Token);
        Check(res2.IsSuccess && res2.Payload is { Length: 10 } r2 && r2[8] == 0x44,
            $"TCP mTLS 1.3 PTE persistent exchange #2 failed: {res2.Error}");

        tls.ClosePteTlsSession();
        Console.WriteLine("TCP + mTLS 1.3 raw binary PTE exchange (fragmented + persistent) succeeded!");
    }
    finally
    {
        try { if (!pteServer.HasExited) pteServer.Kill(); } catch { }
    }

    Console.WriteLine("Ed25519 PEM + Encrypted PKCS#8 Key checks passed.");
}

using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, ApsLogClient.Port);
listener.Start();
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
var payload = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("Dec 17 10:37:22 aps.local kernel: message\n", 1000)));
var sender = Task.Run(async () =>
{
    using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
    await peer.GetStream().WriteAsync(payload.AsMemory(0, 17), deadline.Token);
    await peer.GetStream().WriteAsync(payload.AsMemory(17), deadline.Token);
});
var received = await ApsLogClient.DownloadAsync("127.0.0.1", deadline.Token);
await sender;
Check(received.SequenceEqual(payload), "Receive fragmented TCP stream until EOF with no request frame.");
using var cancelled = new CancellationTokenSource();
cancelled.Cancel();
try { await ApsLogClient.DownloadAsync("127.0.0.1", cancelled.Token); throw new Exception("Cancellation was ignored."); }
catch (OperationCanceledException) { }
Console.WriteLine("All parser, filter and TCP checks passed.");
