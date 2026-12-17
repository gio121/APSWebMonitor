using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using ApsMonitor.Models;

namespace ApsMonitor.Services;

/// <summary>
/// Servicio Singleton que mantiene el estado de la monitorización en tiempo real.
/// Se comunica habitualmente por UDP (puerto 50001) en modo tradicional, o por HTTPS/mTLS (/api/send en puerto 8080)
/// cuando el modo seguro TLS está activado.
/// </summary>
public class MonitorStateService : IDisposable
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SepsaProtocolClient _sepsaClient;
    private readonly InfluxWriterService _influx;
    private readonly TlsSecurityService _tlsSecurity;
    public TlsSecurityService TlsSecurity => _tlsSecurity;
    public bool UseTls => _tlsSecurity.UseTls;
    public string? SessionId { get; private set; }
    private long _lastTimestampNs;

    private CancellationTokenSource? _monitoringCts;
    private UdpClient? _udpClient;

    // ── Configuración ────────────────────────────────────────────────────────────
    private readonly DeviceConnectionHealth _connectionHealth = new();
    private string _ipAddress = "192.168.15.1", _port = "50001";
    public string IpAddress { get => _ipAddress; set { if (_ipAddress != value) _connectionHealth.Reset(); _ipAddress = value; } }
    public string Port { get => _port; set { if (_port != value) _connectionHealth.Reset(); _port = value; } }
    public (bool Communications, bool Control) DeviceConnections => IsConnected ? _connectionHealth.Snapshot() : (false, false);
    public string PayloadHex { get; set; } = "00 00";

    // ── Estado de conexión ───────────────────────────────────────────────────────
    public bool IsConnected { get; private set; } = false;
    public bool IsConnecting { get; private set; } = false;
    public bool IsMonitoring { get; private set; } = false;
    private int _reprogramming;
    private readonly object _operationLock = new();
    private bool _changingProject;
    private int _openPlaybackSessions;
    private bool _resumeAfterPlayback;
    public bool IsPlaybackOpen { get { lock (_operationLock) return _openPlaybackSessions > 0; } }
    private Task _monitoringTask = Task.CompletedTask;
    private readonly SemaphoreSlim _protocolGate = new(1, 1);
    public bool IsReprogramming => Volatile.Read(ref _reprogramming) != 0;
    private bool _downloadingControlEvents;
    public bool IsDownloadingControlEvents { get { lock (_operationLock) return _downloadingControlEvents; } }

    public async Task<byte[]> DownloadControlEventsAsync(ControlEventConfig config, Action<double>? progress, CancellationToken token)
    {
        bool resume;
        string address;
        int port;
        lock (_operationLock)
        {
            if (IsReprogramming || _downloadingControlEvents || _changingProject)
                throw new InvalidOperationException(ApsMonitor.Resources.MonitorResources.Text("Another transfer is in progress on the device."));
            address = IpAddress;
            if (!int.TryParse(Port, out port) || port is < 1 or > 65535)
                throw new InvalidOperationException(ApsMonitor.Resources.MonitorResources.Text("Invalid control UDP port."));
            resume = IsMonitoring;
            _downloadingControlEvents = true;
            StopMonitoring();
        }
        NotifyStateChanged();
        try
        {
            await WaitForMonitoringStoppedAsync();
            return await ApsControlEventsClient.DownloadAsync(address, port, config, progress, token, _tlsSecurity);
        }
        finally
        {
            lock (_operationLock)
            {
                _downloadingControlEvents = false;
                if (resume && IsConnected && IpAddress == address && Port == port.ToString()) StartMonitoring();
            }
            NotifyStateChanged();
        }
    }

    public bool TryBeginReprogramming()
    {
        lock (_operationLock)
        {
            if (_downloadingControlEvents || _changingProject) return false;
            if (Interlocked.CompareExchange(ref _reprogramming, 1, 0) != 0) return false;
            StopMonitoring();
            NotifyStateChanged();
            return true;
        }
    }

    public async Task WaitForMonitoringStoppedAsync()
    {
        await _monitoringTask;
        await _protocolGate.WaitAsync();
        _protocolGate.Release();
    }

    private async Task<SepsaExchangeResult> SendFrameAsync(string targetAddress, int targetPort, byte[] frame, CancellationToken token)
    {
        await _protocolGate.WaitAsync(token);
        try
        {
            if (IsReprogramming || IsDownloadingControlEvents || _changingProject) throw new OperationCanceledException(ApsMonitor.Resources.MonitorResources.Text("Transfer in progress."));

            // Modo TLS / mTLS: Envío cifrado a través de HTTPS POST /api/send
            if (_tlsSecurity.UseTls)
            {
                var tlsResult = await _tlsSecurity.SendSepsaFrameOverTlsAsync(targetAddress, frame, token);
                if (tlsResult.IsSuccess && !token.IsCancellationRequested && IsConnected && targetAddress == IpAddress)
                    _connectionHealth.Observe(tlsResult.Payload);
                return tlsResult;
            }

            // 1. Modo Tradicional: Envío directo por UDP a ControlManager (puerto 50001 habitual en proyectos de comms)
            if (_udpClient != null)
            {
                try
                {
                    IPAddress ip;
                    if (!IPAddress.TryParse(targetAddress, out ip!))
                    {
                        var addresses = await Dns.GetHostAddressesAsync(targetAddress, token);
                        ip = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses[0];
                    }

                    var endpoint = new IPEndPoint(ip, targetPort > 0 ? targetPort : 50001);
                    await _udpClient.SendAsync(frame, frame.Length, endpoint);

                    using var rxCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    rxCts.CancelAfter(TimeSpan.FromMilliseconds(800));

                    UdpReceiveResult rxResult;
                    do { rxResult = await _udpClient.ReceiveAsync(rxCts.Token); }
                    while (!rxResult.RemoteEndPoint.Equals(endpoint));
                    if (!token.IsCancellationRequested && IsConnected && targetAddress == IpAddress)
                        _connectionHealth.Observe(rxResult.Buffer);
                    return SepsaExchangeResult.Success(new Uri($"udp://{targetAddress}:{targetPort}"), System.Net.HttpStatusCode.OK, rxResult.Buffer.Select(b => (int)b).ToArray());
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    return SepsaExchangeResult.Failed(new Uri($"udp://{targetAddress}:{targetPort}"), System.Net.HttpStatusCode.RequestTimeout, "Timeout UDP ControlManager");
                }
                catch (SocketException ex)
                {
                    return SepsaExchangeResult.Failed(new Uri($"udp://{targetAddress}:{targetPort}"), System.Net.HttpStatusCode.BadGateway, ApsMonitor.Resources.MonitorResources.Format("UDP socket error: {0}", ex.Message));
                }
            }

            // 2. Fallback a cliente HTTP si no hay socket UDP inicializado
            var baseUrl = $"{targetAddress}:{targetPort}";
            var result = await _sepsaClient.SendAsync(baseUrl, frame, token);
            if (result.IsSuccess && !token.IsCancellationRequested && IsConnected && targetAddress == IpAddress)
                _connectionHealth.Observe(result.Payload);
            return result;
        }
        finally { _protocolGate.Release(); }
    }

    public void EndReprogramming()
    {
        Interlocked.Exchange(ref _reprogramming, 0);
        NotifyStateChanged();
    }

    // ── Logs de red ─────────────────────────────────────────────────────────────
    private readonly object _logsLock = new();
    private readonly List<MonitorLogEntry> _logs = new();
    public IReadOnlyList<MonitorLogEntry> Logs
    {
        get { lock (_logsLock) { return _logs.ToList(); } }
    }

    public int TotalTxCount { get; private set; }
    public int TotalRxCount { get; private set; }
    public int TotalErCount { get; private set; }

    // ── Valores de señales en tiempo real ───────────────────────────────────────
    private readonly object _valuesLock = new();
    private Dictionary<int, double> _currentValues = new();
    private Dictionary<int, double> _previousValues = new();

    // Metadatos de señales cargadas (necesarios para decodificación)
    private List<Signal> _signals = new();
    private Dictionary<int, List<Signal>> _signalsByNode = new();
    private Dictionary<int, int> _nodeSizes = new();

    // ── Evento de cambio de estado ───────────────────────────────────────────────
    /// <summary>
    /// Se dispara cada vez que el estado del monitor cambia (nueva trama, conexión, etc.).
    /// Las páginas deben suscribirse para re-renderizar: OnStateChanged += () => InvokeAsync(StateHasChanged);
    /// </summary>
    public event Action? OnStateChanged;

    public MonitorStateService(
        IHttpClientFactory httpClientFactory,
        IServiceScopeFactory scopeFactory,
        InfluxWriterService influx,
        TlsSecurityService? tlsSecurity = null)
    {
        _httpClientFactory = httpClientFactory;
        _scopeFactory = scopeFactory;
        _influx = influx;
        _tlsSecurity = tlsSecurity ?? new TlsSecurityService();
        _tlsSecurity.OnChanged += NotifyStateChanged;

        // Crear el cliente SEPSA usando el factory (compatible con Singleton)
        var httpClient = _httpClientFactory.CreateClient("SepsaMonitor");
        _sepsaClient = new SepsaProtocolClient(httpClient);
    }

    // ── API pública ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Conecta al dispositivo y carga las señales desde la base de datos.
    /// </summary>
    public async Task ConnectAsync()
    {
        if (string.IsNullOrWhiteSpace(IpAddress)) return;
        lock (_operationLock)
        {
            if (_changingProject || IsConnecting) return;
            IsConnecting = true;
        }
        _connectionHealth.Reset();
        NotifyStateChanged();

        try
        {
            _udpClient?.Dispose();
            _udpClient = new UdpClient();
            if (OperatingSystem.IsWindows())
            {
                const int SIO_UDP_CONNRESET = -1744830452;
                _udpClient.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
            }

            await Task.Delay(300);

            // Cargar señales desde DB (necesitamos un scope porque ApsDataService es Scoped)
            await LoadSignalsAsync();

            IsConnected = true;
            IsConnecting = false;

            if (_tlsSecurity.UseTls)
            {
                AddLog("Sistema", $"Conectado en modo {_tlsSecurity.ModeDisplayName} (TCP mTLS 1.3) hacia {IpAddress}:{_tlsSecurity.MonitorGatewayTlsPort}.", false, false);
            }
            else
            {
                int targetPort = int.TryParse(Port, out var p) ? p : 50001;
                AddLog("Sistema", $"Conectado a ControlManager UDP en {IpAddress}:{targetPort}. Listo para enviar/recibir.", false, false);
            }
            NotifyStateChanged();
        }
        catch (Exception ex)
        {
            IsConnecting = false;
            IsConnected = false;
            AddLog("Error", $"Error al conectar: {ex.Message}", false, true);
            NotifyStateChanged();
        }
    }

    /// <summary>
    /// Desconecta y detiene cualquier monitorización activa.
    /// </summary>
    public void Disconnect()
    {
        lock (_operationLock) _resumeAfterPlayback = false;
        _connectionHealth.Reset();
        StopMonitoring();
        IsConnected = false;
        try { _udpClient?.Dispose(); } catch { }
        _udpClient = null;
        _tlsSecurity.ClosePteTlsSession();
        AddLog(ApsMonitor.Resources.MonitorResources.Text("System"), ApsMonitor.Resources.MonitorResources.Text("Disconnected. Monitoring stopped."), false, false);
        NotifyStateChanged();
    }

    public async Task ChangeProjectAsync(Func<Task> activate)
    {
        lock (_operationLock)
        {
            if (_changingProject || IsConnecting || IsReprogramming || _downloadingControlEvents)
                throw new InvalidOperationException(ApsMonitor.Resources.MonitorResources.Text("Wait for the connection or transfer to finish before changing projects."));
            _changingProject = true;
            Disconnect();
        }
        try
        {
            await WaitForMonitoringStoppedAsync();
            lock (_valuesLock)
            {
                _currentValues.Clear();
                _previousValues.Clear();
                _signals = [];
                _signalsByNode = new();
                _nodeSizes = new();
                SessionId = null;
            }
            await activate();
        }
        finally
        {
            lock (_operationLock) _changingProject = false;
            NotifyStateChanged();
        }
    }

    /// <summary>
    /// Inicia el bucle de monitorización continua (alterna tramas 0x1A y 0x1D).
    /// </summary>
    public void StartMonitoring()
    {
        lock (_operationLock)
        {
            if (!IsConnected || IsMonitoring || IsReprogramming || _downloadingControlEvents || _changingProject || _openPlaybackSessions > 0) return;

            IsMonitoring = true;
            SessionId = $"{DateTime.UtcNow:yyyyMMddTHHmmssZ}_{Guid.NewGuid():N}";
            _monitoringCts = new CancellationTokenSource();

            string transportLabel = _tlsSecurity.UseTls ? $"TLS ({_tlsSecurity.ModeDisplayName})" : "UDP";
            AddLog("Sistema", $"Monitorización continua iniciada ({transportLabel}): enviando tramas 1A y 1D alternadas cada 100ms.", false, false);
            NotifyStateChanged();

            _monitoringTask = RunMonitoringLoopAsync(_monitoringCts.Token, SessionId);
        }
    }

    /// <summary>
    /// Suspende la monitorización hasta cerrar todas las sesiones de reproducción.
    /// </summary>
    public IDisposable SuspendForSession()
    {
        lock (_operationLock)
        {
            if (_openPlaybackSessions++ == 0)
                _resumeAfterPlayback = IsMonitoring;
            StopMonitoring();
        }
        NotifyStateChanged();
        return new PlaybackSuspension(this);
    }

    private void ReleasePlaybackSession()
    {
        lock (_operationLock)
        {
            if (--_openPlaybackSessions == 0)
            {
                bool resume = _resumeAfterPlayback;
                _resumeAfterPlayback = false;
                if (resume) StartMonitoring();
            }
        }
        NotifyStateChanged();
    }

    private sealed class PlaybackSuspension(MonitorStateService owner) : IDisposable
    {
        private MonitorStateService? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ReleasePlaybackSession();
    }

    /// <summary>Detiene el bucle de monitorización.</summary>
    public void StopMonitoring()
    {
        if (!IsMonitoring) return;

        IsMonitoring = false;
        try
        {
            _monitoringCts?.Cancel();
            _monitoringCts?.Dispose();
        }
        catch { }
        _monitoringCts = null;
    }

    /// <summary>
    /// Envía una única trama de prueba y registra TX/RX en el log.
    /// </summary>
    public async Task SendTestFrameAsync()
    {
        if (!IsConnected || IsReprogramming || IsDownloadingControlEvents) return;

        try
        {
            int targetPort = int.TryParse(Port, out var p) ? p : 50001;
            var payload = SepsaProtocolClient.ParsePayload(PayloadHex);
            var frame = _sepsaClient.BuildFrame(payload);

            AddLog(ApsMonitor.Resources.MonitorResources.Text("Frame"), $"TX {SepsaProtocolClient.ToHex(frame)}", true, false);
            NotifyStateChanged();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var response = await SendFrameAsync(IpAddress, targetPort, frame, cts.Token);

            if (response.IsSuccess)
            {
                AddLog(ApsMonitor.Resources.MonitorResources.Text("Response"), $"RX {SepsaProtocolClient.ToHex(response.Payload)}", false, false);
                ProcessIncomingFrame(response.Payload);
            }
            else
            {
                AddLog(ApsMonitor.Resources.MonitorResources.Text("Error"), ApsMonitor.Resources.MonitorResources.Format("Failure at {0}. Code: {1}. {2}", response.Endpoint, response.StatusCode, response.Error), false, true);
            }
        }
        catch (Exception ex)
        {
            AddLog(ApsMonitor.Resources.MonitorResources.Text("Exception"), ex.Message, false, true);
        }

        NotifyStateChanged();
    }

    /// <summary>
    /// Envía un comando SEPSA al Control Board (start/stop/reset).
    /// Construye un apsCommandFrame con frameType y subCmd y lo envía por UDP o HTTPS/mTLS.
    /// El envío es "fire-and-forget": no confirma la ejecución del comando.
    /// Serializado entre intercambios de monitorización mediante _protocolGate.
    /// SubCmds conocidos: Stop AC=0x0005, Start AC=0x0006, Stop DC=0x0003, Start DC=0x0004,
    ///                     Stop APS=0x00FE, Start APS=0x00FF.
    /// Reset: frameType=0x2A, subCmd: Chopper=0x0000, LVPS=0x0001, Inversor=0x0004.
    /// </summary>
    public Task<bool> SendControlCommandAsync(byte frameType, ushort subCmd, CancellationToken token = default)
    {
        if (frameType == 0x6A) throw new ArgumentException(ApsMonitor.Resources.MonitorResources.Text("6A commands require a variable and a value."));
        byte[] payload = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(payload, subCmd);
        return SendControlFrameAsync(ReprogrammingProtocol.Frame(2, frameType, payload), token);
    }

    public async Task<bool> SendControlCommandAsync(ScadaCommand command, CancellationToken token = default)
    {
        Signal? signal = null;
        if (command.FrameType == 0x6A && command.SignalId.HasValue)
        {
            using var scope = _scopeFactory.CreateScope();
            signal = await scope.ServiceProvider.GetRequiredService<ApsDataService>().GetSignalAsync(command.SignalId.Value);
        }
        return await SendControlFrameAsync(ControlCommandProtocol.Build(command, signal), token);
    }

    private async Task<bool> SendControlFrameAsync(byte[] frame, CancellationToken token)
    {
        bool acquired = false;
        try
        {
            if (!IsConnected || !IsMonitoring || IsReprogramming || (!_tlsSecurity.UseTls && _udpClient is null))
                throw new InvalidOperationException(ApsMonitor.Resources.MonitorResources.Text("Sending requires active monitoring and no firmware update in progress."));
            string address = IpAddress;
            if (!int.TryParse(Port, out int port) || port is < 1 or > 65535)
                throw new InvalidOperationException(ApsMonitor.Resources.MonitorResources.Text("Invalid control UDP port."));

            if (_tlsSecurity.UseTls)
            {
                await _protocolGate.WaitAsync(token);
                acquired = true;
                if (!IsConnected || !IsMonitoring || IsReprogramming || address != IpAddress || Port != port.ToString())
                    throw new InvalidOperationException(ApsMonitor.Resources.MonitorResources.Text("Monitoring stopped or the target changed before sending."));

                var tlsRes = await _tlsSecurity.SendSepsaFrameOverTlsAsync(address, frame, token);
                if (!tlsRes.IsSuccess)
                    throw new InvalidOperationException($"Error TLS ({tlsRes.StatusCode}): {tlsRes.Error}");

                AddLog("Comando", $"TX CMD [TCP mTLS 1.3] {SepsaProtocolClient.ToHex(frame)} · enviado por MonitorGateway", true, false);
                return true;
            }

            if (!IPAddress.TryParse(address, out var ip))
                ip = (await Dns.GetHostAddressesAsync(address, token)).First(a => a.AddressFamily == AddressFamily.InterNetwork);

            // Interleave a single command between polling exchanges; do not consume
            // monitoring responses here and do not retry potentially non-idempotent commands.
            await _protocolGate.WaitAsync(token);
            acquired = true;
            if (!IsConnected || !IsMonitoring || IsReprogramming || _udpClient is null || address != IpAddress || Port != port.ToString())
                throw new InvalidOperationException(ApsMonitor.Resources.MonitorResources.Text("Monitoring stopped or the target changed before sending."));
            await _udpClient.SendAsync(frame, new IPEndPoint(ip, port), token);
            AddLog(ApsMonitor.Resources.MonitorResources.Text("Command"), ApsMonitor.Resources.MonitorResources.Format("TX CMD {0} · sent, execution not confirmed", SepsaProtocolClient.ToHex(frame)), true, false);
            return true;
        }
        catch (Exception ex)
        {
            AddLog(ApsMonitor.Resources.MonitorResources.Text("Error"), ApsMonitor.Resources.MonitorResources.Format("Unable to send command: {0}", ex.Message), false, true);
            return false;
        }
        finally
        {
            if (acquired) _protocolGate.Release();
            NotifyStateChanged();
        }
    }

    /// <summary>
    /// Limpia el log de red.
    /// </summary>
    public void ClearLogs()
    {
        lock (_logsLock)
        {
            _logs.Clear();
            TotalTxCount = 0;
            TotalRxCount = 0;
            TotalErCount = 0;
        }
        NotifyStateChanged();
    }

    /// <summary>
    /// Devuelve un snapshot de los valores actuales de todas las señales (signalId → valor físico).
    /// </summary>
    public Dictionary<int, double> GetCurrentValues()
    {
        lock (_valuesLock) { return new Dictionary<int, double>(_currentValues); }
    }

    /// <summary>
    /// Devuelve las señales cargadas desde la base de datos.
    /// </summary>
    public IReadOnlyList<Signal> Signals => _signals;

    // ── Bucle de monitorización ──────────────────────────────────────────────────

    private async Task RunMonitoringLoopAsync(CancellationToken cancellationToken, string sessionId)
    {
        byte currentFrameType = 0x1A;

        try
        {
            while (!cancellationToken.IsCancellationRequested && IsConnected)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();

                try
                {
                    int targetPort = int.TryParse(Port, out var p) ? p : 50001;
                    var payload = SepsaProtocolClient.ParsePayload(PayloadHex);
                    var frame = _sepsaClient.BuildFrame(payload, messageType: currentFrameType);

                    AddLog(ApsMonitor.Resources.MonitorResources.Text("Frame"), $"TX [{currentFrameType:X2}] {SepsaProtocolClient.ToHex(frame)}", true, false);

                    using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    reqCts.CancelAfter(_tlsSecurity.UseTls ? 1500 : 500);

                    var response = await SendFrameAsync(IpAddress, targetPort, frame, reqCts.Token);
                    if (response.IsSuccess)
                    {
                        AddLog(ApsMonitor.Resources.MonitorResources.Text("Response"), $"RX [{currentFrameType:X2}] {SepsaProtocolClient.ToHex(response.Payload)}", false, false);
                        if (!cancellationToken.IsCancellationRequested)
                            ProcessIncomingFrame(response.Payload, sessionId);
                    }
                    else
                    {
                        AddLog(ApsMonitor.Resources.MonitorResources.Text("Error"), ApsMonitor.Resources.MonitorResources.Format("Failure at {0}. Code: {1}. {2}", response.Endpoint, response.StatusCode, response.Error), false, true);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (OperationCanceledException)
                {
                    AddLog("Timeout", $"Sin respuesta en trama [{currentFrameType:X2}]", false, true);
                }
                catch (Exception ex)
                {
                    AddLog(ApsMonitor.Resources.MonitorResources.Text("Exception"), ApsMonitor.Resources.MonitorResources.Format("Unable to send frame [{0:X2}]: {1}", currentFrameType, ex.Message), false, true);
                }

                // Alternar tipo de trama: 1A → 1D → 1A …
                currentFrameType = (currentFrameType == 0x1A) ? (byte)0x1D : (byte)0x1A;

                NotifyStateChanged();

                sw.Stop();
                var remainingMs = (int)(100 - sw.ElapsedMilliseconds);
                if (remainingMs > 0)
                    await Task.Delay(remainingMs, cancellationToken);
                else
                    await Task.Delay(1, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelación esperada
        }
        catch (Exception ex)
        {
            AddLog(ApsMonitor.Resources.MonitorResources.Text("Exception"), ApsMonitor.Resources.MonitorResources.Format("Monitoring loop error: {0}", ex.Message), false, true);
        }
        finally
        {
            if (SessionId == sessionId) IsMonitoring = false;
            NotifyStateChanged();
        }
    }

    // ── Procesamiento de tramas ──────────────────────────────────────────────────

    /// <summary>
    /// Decodifica una trama de respuesta según el protocolo SEPSA.
    /// Lógica idéntica a SessionParserService.Parse() y Monitor.razor.ProcessIncomingFrame().
    /// </summary>
    private void ProcessIncomingFrame(byte[] frameData, string? sessionId = null)
    {
        if (frameData == null || frameData.Length < 7 || _signals.Count == 0) return;

        int payloadLength = frameData.Length - 7;
        if (payloadLength <= 0) return;

        // Identificar nodo por tamaño de payload
        int? matchingNode = null;
        int minDiff = int.MaxValue;
        foreach (var kvp in _nodeSizes)
        {
            int diff = Math.Abs(payloadLength - kvp.Value);
            if (diff < minDiff)
            {
                minDiff = diff;
                matchingNode = kvp.Key;
            }
        }

        if (!matchingNode.HasValue || !_signalsByNode.TryGetValue(matchingNode.Value, out var nodeSignals))
            return;

        lock (_valuesLock)
        {
            var timestampNs = Math.Max((DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) * 100, _lastTimestampNs + 1);
            _lastTimestampNs = timestampNs;
            foreach (var sig in nodeSignals)
            {
                int offset = sig.BytePosicion + 6;
                if (offset + SessionParserService.GetByteSize(sig.TipoVariable) <= frameData.Length)
                {
                    double rawValue = SessionParserService.ReadValue(frameData, offset, sig.TipoVariable);
                    double physValue = ApsCalculationUtils.CalculatePhysical(rawValue, sig.Escala, sig.Offset);

                    _previousValues[sig.Id] = _currentValues.TryGetValue(sig.Id, out var prev) ? prev : physValue;
                    _currentValues[sig.Id] = physValue;
                    if (sessionId != null)
                        _influx.Enqueue($"{IpAddress}:{Port}", sessionId, sig.NodoNumero, sig.Id, sig.Tag, physValue, timestampNs);
                }
            }
        }
    }

    // ── Carga de señales ─────────────────────────────────────────────────────────

    private async Task LoadSignalsAsync()
    {
        try
        {
            // ApsDataService es Scoped → necesitamos crear un scope temporal
            using var scope = _scopeFactory.CreateScope();
            var dataService = scope.ServiceProvider.GetRequiredService<ApsDataService>();

            _signals = await dataService.GetSignalsAsync();

            _signalsByNode = _signals
                .GroupBy(s => s.NodoNumero)
                .ToDictionary(g => g.Key, g => g.ToList());

            _nodeSizes = _signalsByNode.ToDictionary(
                kvp => kvp.Key,
                kvp => kvp.Value.Count > 0
                    ? kvp.Value.Max(s => s.BytePosicion + SessionParserService.GetByteSize(s.TipoVariable))
                    : 0);
        }
        catch (Exception ex)
        {
            AddLog(ApsMonitor.Resources.MonitorResources.Text("Error"), ApsMonitor.Resources.MonitorResources.Format("Unable to load signals: {0}", ex.Message), false, true);
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────

    private void AddLog(string prefix, string message, bool isSent, bool isError)
    {
        lock (_logsLock)
        {
            if (isSent)
                TotalTxCount++;
            else if (isError)
                TotalErCount++;
            else if (prefix != "System")
                TotalRxCount++;

            _logs.Add(new MonitorLogEntry
            {
                Timestamp = DateTime.Now,
                Message = $"[{prefix}] {message}",
                IsSent = isSent,
                IsError = isError
            });

            // Conservar máximo 100 entradas
            if (_logs.Count > 100)
                _logs.RemoveAt(0);
        }
    }

    private void NotifyStateChanged()
    {
        // Invocar cada suscriptor de forma independiente:
        // si un componente está disposed o desconectado no interrumpe al resto.
        var handlers = OnStateChanged?.GetInvocationList();
        if (handlers == null) return;
        foreach (var handler in handlers)
        {
            try
            {
                ((Action)handler)();
            }
            catch { /* Componente desconectado o disposed, ignorar */ }
        }
    }

    public void Dispose()
    {
        _tlsSecurity.OnChanged -= NotifyStateChanged;
        StopMonitoring();
        _monitoringCts?.Dispose();
        try { _udpClient?.Dispose(); } catch { }
        _protocolGate.Dispose();
    }
}

/// <summary>Entrada del log de red de monitorización.</summary>
public class MonitorLogEntry
{
    public DateTime Timestamp { get; set; }
    public string Message { get; set; } = "";
    public bool IsSent { get; set; }
    public bool IsError { get; set; }
}
