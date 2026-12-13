using IoT.Application.Common.Interfaces;
using IoT.Domain.Common;
using IoT.Domain.Entities;
using IoT.Domain.Enums;
using IoT.Domain.Repositories;
using IoT.Protocols;
using IoT.Protocols.Contracts;
using MediatR;
using Microsoft.Extensions.Logging;

namespace IoT.Application.Ingestion.Commands;

/// <summary>
/// Ingesta de telemetría. <paramref name="TransportProtocol"/> es opcional: cuando se
/// indica (p.ej. "TCP-QUECLINK" desde el gateway multi-protocolo), el decode se enruta por
/// ese hint vía CanHandle del adaptador, en vez de depender del patrón de tópico.
///
/// <paramref name="TransportDeviceIdentifier"/> es la identidad YA AUTENTICADA por el
/// transporte: el ChipId que el broker MQTT verificó contra el hash de la ApiKey del
/// dispositivo al aceptar la conexión (o el IMEI que el gateway TCP validó contra el
/// registro). Sólo debe venir informada cuando la credencial es POR DISPOSITIVO; con una
/// ApiKey global de bootstrap (simulador) el publicador puede hablar por varios equipos y
/// no hay identidad única que propagar. Cuando viene, manda sobre la que se deduzca del
/// tópico o del payload, que no están autenticados: sin esto, una trama con el tópico fijo
/// (telemetry/accidents, ota/&lt;dev&gt;/progress, device_switch1_state…) se atribuía a un
/// dispositivo inventado a partir del último segmento del tópico y se rechazaba por "no
/// aprovisionado", perdiendo la trama aunque la plataforma SÍ conocía al emisor.
/// </summary>
/// <remarks>
/// <paramref name="CredentialTenantId"/>: el tenant al que está ACOTADA la credencial del
/// transporte, cuando la hay. Sólo lo informa el broker MQTT para una credencial de
/// bootstrap (multi-equipo) resuelta contra el tenant dueño; una credencial POR DISPOSITIVO
/// no lo necesita, porque <paramref name="TransportDeviceIdentifier"/> ya fija la identidad
/// exacta. Cuando viene informado, la ingesta RECHAZA toda trama cuyo dispositivo resuelto
/// pertenezca a otro tenant (cierra MEDIUM-2: con la antigua clave global, sin tenant, se
/// inyectaba telemetría atribuida a equipos de cualquier tenant). null = sin acotar por
/// credencial (HTTP, webhook, gateways TCP, worker), que tienen su propia identidad y no
/// deben verse afectados por esta comprobación.
/// </remarks>
public sealed record IngestTelemetryCommand(
    string Topic,
    string Payload,
    string Source = "real",
    string? TransportProtocol = null,
    string? TransportDeviceIdentifier = null,
    string? TransportMessageId = null,
    Guid? CredentialTenantId = null,
    bool EnforceHttpDeviceAuth = false,
    bool RequireHttpDeviceKey = false,
    string? ProvidedDeviceKey = null) : IRequest<Result>;

public sealed class IngestTelemetryCommandHandler : IRequestHandler<IngestTelemetryCommand, Result>
{
    private readonly ICompositeProtocolAdapter _protocolAdapter;
    private readonly IDeviceRepository _deviceRepository;
    private readonly ITenantRepository _tenantRepository;
    private readonly IStateCacheService _stateCache;
    private readonly ITelemetryStore _telemetryStore;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILogger<IngestTelemetryCommandHandler> _logger;
    private readonly IFleetNotificationService? _notificationService;
    private readonly ITenantContext? _tenantContext;
    private readonly IAuditLogRepository? _auditLogRepository;
    private readonly IFirmwareOtaService? _firmwareOtaService;
    private readonly IDeviceCommandRepository? _commandRepository;
    private readonly IUnprovisionedDeviceAuditThrottle? _unprovisionedAuditThrottle;
    private readonly IDeviceAttributeRepository? _attributeRepository;
    private readonly IOutboundWebhookDispatcher? _webhookDispatcher;
    private readonly Protocols.ITenantConverterResolver? _converterResolver;
    private readonly IProtocolRegistry? _protocolRegistry;
    private readonly IDeviceApiKeyService? _apiKeyService;
    private readonly ISmartHomeStateReporter? _smartHomeStateReporter;

    public IngestTelemetryCommandHandler(
        ICompositeProtocolAdapter protocolAdapter,
        IDeviceRepository deviceRepository,
        ITenantRepository tenantRepository,
        IStateCacheService stateCache,
        ITelemetryStore telemetryStore,
        IUnitOfWork unitOfWork,
        ILogger<IngestTelemetryCommandHandler> logger,
        IFleetNotificationService? notificationService = null,
        ITenantContext? tenantContext = null,
        IAuditLogRepository? auditLogRepository = null,
        IFirmwareOtaService? firmwareOtaService = null,
        IDeviceCommandRepository? commandRepository = null,
        IUnprovisionedDeviceAuditThrottle? unprovisionedAuditThrottle = null,
        IDeviceAttributeRepository? attributeRepository = null,
        IOutboundWebhookDispatcher? webhookDispatcher = null,
        Protocols.ITenantConverterResolver? converterResolver = null,
        IProtocolRegistry? protocolRegistry = null,
        IDeviceApiKeyService? apiKeyService = null,
        ISmartHomeStateReporter? smartHomeStateReporter = null)
    {
        _protocolAdapter = protocolAdapter;
        _deviceRepository = deviceRepository;
        _tenantRepository = tenantRepository;
        _stateCache = stateCache;
        _telemetryStore = telemetryStore;
        _unitOfWork = unitOfWork;
        _logger = logger;
        _notificationService = notificationService;
        _tenantContext = tenantContext;
        _auditLogRepository = auditLogRepository;
        _firmwareOtaService = firmwareOtaService;
        _commandRepository = commandRepository;
        _unprovisionedAuditThrottle = unprovisionedAuditThrottle;
        _attributeRepository = attributeRepository;
        _webhookDispatcher = webhookDispatcher;
        _converterResolver = converterResolver;
        _protocolRegistry = protocolRegistry;
        _apiKeyService = apiKeyService;
        _smartHomeStateReporter = smartHomeStateReporter;
    }

    public async Task<Result> Handle(IngestTelemetryCommand request, CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        Common.Observability.IoTMetrics.TelemetryReceivedCounter.Add(
            1,
            new KeyValuePair<string, object?>("topic", NormalizeTopicForMetrics(request.Topic)),
            new KeyValuePair<string, object?>("source", NormalizeSourceForMetrics(request.Source)));

        try
        {
            // 1. Decode payload via Protocol Adapter. Con hint de transporte (gateway TCP
            //    multi-protocolo) se enruta por TransportProtocol; si no, por tópico/payload.
            var decodeResult = string.IsNullOrEmpty(request.TransportProtocol)
                ? _protocolAdapter.Decode(request.Topic, request.Payload)
                : _protocolAdapter.Decode(TransportMessage.Create(
                    topicOrRoute: request.Topic,
                    payload: request.Payload,
                    transportProtocol: request.TransportProtocol,
                    source: request.Source));
            if (decodeResult.IsFailure)
            {
                _logger.LogWarning("Failed to decode telemetry on topic '{Topic}': {Error}", request.Topic, decodeResult.Error.Message);
                return decodeResult;
            }

            var ev = decodeResult.Value;

            // 1b. Identidad: la autenticada por el transporte manda sobre la deducida del
            //     tópico/payload (que no está autenticada). Ver nota en el record.
            if (!string.IsNullOrWhiteSpace(request.TransportDeviceIdentifier))
            {
                if (string.IsNullOrWhiteSpace(ev.DeviceIdentifier) ||
                    IsPlaceholderIdentifier(ev.DeviceIdentifier))
                {
                    _logger.LogDebug(
                        "Identidad no deducible del tópico '{Topic}'; se usa la autenticada por el transporte: {ChipId}",
                        request.Topic, request.TransportDeviceIdentifier);
                }
                else if (!string.Equals(ev.DeviceIdentifier, request.TransportDeviceIdentifier, StringComparison.OrdinalIgnoreCase))
                {
                    // El payload declara un equipo distinto al que se autenticó. Es un
                    // intento de suplantación entre tenants o un firmware mal configurado:
                    // se registra y se impone la identidad autenticada.
                    _logger.LogWarning(
                        "La trama en '{Topic}' declara el dispositivo '{Declared}' pero la conexión se autenticó como '{Authenticated}'. Se usa la autenticada.",
                        request.Topic, ev.DeviceIdentifier, request.TransportDeviceIdentifier);
                }

                ev.DeviceIdentifier = request.TransportDeviceIdentifier!;
            }

            if (string.IsNullOrWhiteSpace(ev.DeviceIdentifier) || IsPlaceholderIdentifier(ev.DeviceIdentifier))
            {
                // Sin identidad fiable no se puede resolver tenant ni dispositivo. Se rechaza
                // SIN auditar como "dispositivo descubierto": antes se fabricaba un ChipId
                // con el último segmento del tópico y cada trama creaba una fila de AuditLog
                // para un equipo fantasma ('progress', 'status', 'accidents'…).
                _logger.LogWarning(
                    "Trama descartada en '{Topic}': no se pudo determinar la identidad del dispositivo.",
                    request.Topic);
                return Result.Failure(new Error("Ingestion.UnidentifiedDevice",
                    $"Could not determine the device identity for topic '{request.Topic}'. Telemetry rejected."));
            }

            // 1c. Saneado de secretos ANTES de hashear y persistir. Algunos firmwares
            //     mandan credenciales en la trama (Fligo incluye la contraseña WiFi en
            //     claro) y tanto los atributos como el RawPayload se guardan en base y se
            //     devuelven en el histórico.
            IoT.Protocols.Security.TelemetryRedaction.RedactAttributes(ev.Attributes);
            ev.RawPayload = IoT.Protocols.Security.TelemetryRedaction.RedactPayload(ev.RawPayload);

            if (string.IsNullOrWhiteSpace(ev.MessageId) && !string.IsNullOrWhiteSpace(request.TransportMessageId))
            {
                ev.MessageId = request.TransportMessageId;
            }

            string messageId = ev.MessageId ?? ComputeCryptographicMessageId(ev.DeviceIdentifier, ev.RecordedAt, ev.RawPayload);
            bool deduplicatedEarly = false;

            // Fast-path deduplication when neither external HTTP device auth nor bootstrap tenant binding applies
            if (!request.EnforceHttpDeviceAuth && !request.CredentialTenantId.HasValue)
            {
                bool isDuplicateEarly = await _stateCache.IsDuplicateMessageAsync(ev.DeviceIdentifier, ev.RecordedAt, messageId, TimeSpan.FromMinutes(30), cancellationToken);
                if (isDuplicateEarly)
                {
                    Common.Observability.IoTMetrics.TelemetryDeduplicatedCounter.Add(1);
                    _logger.LogDebug("Duplicate message discarded for device '{DeviceIdentifier}', MsgId: {MessageId}", ev.DeviceIdentifier, messageId);
                    return Result.Success();
                }
                deduplicatedEarly = true;
            }

            // 2. Resolve device and enforce transport/HTTP device credentials BEFORE writing deduplication state on untrusted/tenant-bound paths.
            if (_tenantContext != null)
            {
                _tenantContext.IsSystemOperation = true;
            }

            var device = await _deviceRepository.GetByChipIdGlobalAsync(ev.DeviceIdentifier, cancellationToken);
            if (device is null)
            {
                _logger.LogWarning("Telemetry received from unprovisioned device '{DeviceIdentifier}' on topic '{Topic}'.",
                    ev.DeviceIdentifier, request.Topic);

                bool shouldAudit = _unprovisionedAuditThrottle?.ShouldAudit(ev.DeviceIdentifier) ?? true;
                if (_auditLogRepository != null && shouldAudit)
                {
                    var auditLog = new AuditLog(
                        id: Guid.NewGuid(),
                        tenantId: Guid.Empty,
                        userId: null,
                        username: "System.Ingestion",
                        action: "DeviceDiscovered",
                        details: $"Unprovisioned device '{ev.DeviceIdentifier}' detected on topic '{request.Topic}'. Telemetry rejected.",
                        ipAddress: null,
                        userAgent: "IoT.Worker");

                    await _auditLogRepository.AddAsync(auditLog, cancellationToken);
                    await _unitOfWork.SaveChangesAsync(cancellationToken);
                }

                return Result.Failure(new Error("Ingestion.DeviceNotProvisioned",
                    $"Device with ChipId '{ev.DeviceIdentifier}' is not provisioned in the system. Telemetry rejected."));
            }

            // Cap persisted RawPayload length to protect PostgreSQL JSONB storage from oversized pre-auth/authenticated blobs
            if (ev.RawPayload is { Length: > 65_536 })
            {
                ev.RawPayload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    truncated = true,
                    originalBytes = ev.RawPayload.Length
                });
            }

            // Verify per-device HTTP credentials directly against the canonical decoded device entity
            // (eliminates any parser differential between controller pre-checks and protocol adapters).
            bool hasVerifiedHttpCredential = false;
            if (request.EnforceHttpDeviceAuth)
            {
                if (device.HasMqttApiKey)
                {
                    if (_apiKeyService is null ||
                        string.IsNullOrWhiteSpace(request.ProvidedDeviceKey) ||
                        string.IsNullOrEmpty(device.MqttApiKeyHash) ||
                        !_apiKeyService.Verify(request.ProvidedDeviceKey, device.MqttApiKeyHash))
                    {
                        _logger.LogWarning(
                            "HTTP/webhook ingestion rejected for decoded device '{ChipId}': missing or invalid device API key.",
                            device.ChipId);
                        return Result.Failure(new Error("Ingestion.UnauthorizedDeviceKey", "Invalid or missing device API key."));
                    }
                    hasVerifiedHttpCredential = true;
                }
                else if (!string.IsNullOrWhiteSpace(request.ProvidedDeviceKey) && _attributeRepository is not null)
                {
                    var srvAttrs = await _attributeRepository.GetByDeviceAndScopeAsync(device.Id, AttributeScope.Server, cancellationToken);
                    string? storedDevKey = srvAttrs.FirstOrDefault(a => string.Equals(a.Key, "device_key", StringComparison.OrdinalIgnoreCase))?.Value;
                    if (!string.IsNullOrWhiteSpace(storedDevKey) &&
                        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                            System.Text.Encoding.UTF8.GetBytes(request.ProvidedDeviceKey.Trim()),
                            System.Text.Encoding.UTF8.GetBytes(storedDevKey.Trim())))
                    {
                        hasVerifiedHttpCredential = true;
                    }
                    else if (request.RequireHttpDeviceKey)
                    {
                        return Result.Failure(new Error("Ingestion.UnauthorizedDeviceKey", "Invalid or missing device API key."));
                    }
                }
                else if (request.RequireHttpDeviceKey)
                {
                    return Result.Failure(new Error("Ingestion.UnauthorizedDeviceKey", "Invalid or missing device API key."));
                }
            }

            if (request.CredentialTenantId.HasValue)
            {
                if (device.TenantId != request.CredentialTenantId.Value)
                {
                    _logger.LogWarning(
                        "Trama RECHAZADA por tenant cruzado: credencial del tenant {CredentialTenant} intentó publicar como el dispositivo {ChipId} del tenant {DeviceTenant}.",
                        request.CredentialTenantId.Value, device.ChipId, device.TenantId);

                    return Result.Failure(new Error("Ingestion.DeviceNotProvisioned",
                        $"Device with ChipId '{ev.DeviceIdentifier}' is not provisioned in the system. Telemetry rejected."));
                }

                // Shared tenant BootstrapApiKey must NEVER bypass per-device HasMqttApiKey enforcement!
                if (device.HasMqttApiKey)
                {
                    _logger.LogWarning(
                        "Trama MQTT de bootstrap rechazada para '{ChipId}': el dispositivo tiene ApiKey propia y no admite credenciales compartidas.",
                        device.ChipId);
                    return Result.Failure(new Error("Ingestion.UnauthorizedDeviceKey",
                        $"Device '{device.ChipId}' requires its dedicated per-device API key."));
                }
            }

            bool isPerDeviceTransportAuth =
                !string.IsNullOrWhiteSpace(request.TransportDeviceIdentifier) &&
                string.Equals(request.TransportDeviceIdentifier, device.ChipId, StringComparison.OrdinalIgnoreCase);
            bool isTcpGatewayTransport =
                request.TransportProtocol?.StartsWith("TCP-", StringComparison.OrdinalIgnoreCase) == true;
            bool canMutateDeviceControlState =
                (isPerDeviceTransportAuth && !isTcpGatewayTransport) || hasVerifiedHttpCredential;
            bool canAcknowledgeDeviceCommands =
                canMutateDeviceControlState || (isPerDeviceTransportAuth && isTcpGatewayTransport && !device.HasMqttApiKey);

            if (_tenantContext != null)
            {
                _tenantContext.TenantId = device.TenantId;
                _tenantContext.IsSystemOperation = false;
            }

            if (device.AdminStatus != DeviceAdminStatus.Active)
            {
                _logger.LogWarning("Device {ChipId} is suspended or revoked. Rejecting telemetry.", device.ChipId);
                return Result.Failure(new Error("Ingestion.DeviceNotActive", $"Device '{device.ChipId}' is not active."));
            }

            // 3. Cryptographic MessageId & Deduplication check (E2-03) — executed ONLY after auth/active validation
            if (!deduplicatedEarly)
            {
                bool isDuplicate = await _stateCache.IsDuplicateMessageAsync(ev.DeviceIdentifier, ev.RecordedAt, messageId, TimeSpan.FromMinutes(30), cancellationToken);
                if (isDuplicate)
                {
                    Common.Observability.IoTMetrics.TelemetryDeduplicatedCounter.Add(1);
                    _logger.LogDebug("Duplicate message discarded for device '{DeviceIdentifier}', MsgId: {MessageId}", ev.DeviceIdentifier, messageId);
                    return Result.Success();
                }
            }

        // === TB-2: Costura de convertidor dinámico por tenant (adopción ThingsBoard) =================
        // Con el tenant del dispositivo ya resuelto y fijado, si ESTE tenant tiene un convertidor
        // dinámico (script Jint) habilitado para el perfil/protocolo del mensaje, la decodificación de
        // CONTENIDO (métricas/atributos/posición) la hace ese script, resuelto y ejecutado a través de
        // un IProtocolConnector. La identidad (autenticada por el transporte), el instante (RecordedAt),
        // el MessageId y el RawPayload los fija el pipeline NATIVO y el script no los toca: así dedup,
        // anti-skew y la redacción ya aplicados siguen siendo coherentes.
        //
        // FAIL-SAFE (obligatorio en ruta caliente): cualquier fallo del script —sandbox excedido,
        // excepción, salida inválida— o de su resolución NO interrumpe la ingesta: se registra y se
        // conserva la decodificación nativa. Todo el bloque va envuelto para que jamás escape una
        // excepción no controlada.
        if (_converterResolver != null)
        {
            try
            {
                var connector = await ResolveTenantUplinkConnectorAsync(device.TenantId, request, cancellationToken);
                if (connector != null)
                {
                    var scriptMsg = TransportMessage.Create(
                        topicOrRoute: request.Topic,
                        payload: request.Payload,
                        transportProtocol: string.IsNullOrEmpty(request.TransportProtocol) ? "MQTT" : request.TransportProtocol!,
                        source: request.Source);

                    var scriptResult = connector.UplinkConverter.ConvertUplink(scriptMsg);
                    if (scriptResult.IsSuccess)
                    {
                        var scriptEv = scriptResult.Value;
                        ev.NumericMetrics = scriptEv.NumericMetrics;
                        ev.Attributes = scriptEv.Attributes;
                        ev.Position = scriptEv.Position;
                        // El script re-interpreta el contenido: re-redactar los atributos resultantes
                        // (la redacción del paso 1c se hizo sobre los atributos del decode nativo).
                        IoT.Protocols.Security.TelemetryRedaction.RedactAttributes(ev.Attributes);
                        _logger.LogDebug(
                            "Telemetría de {ChipId} decodificada por el convertidor dinámico del tenant (conector '{Connector}').",
                            device.ChipId, connector.ConnectorName);
                    }
                    else
                    {
                        _logger.LogWarning(
                            "El convertidor dinámico del tenant para {ChipId} falló ({Code}); se usa la decodificación nativa. {Message}",
                            device.ChipId, scriptResult.Error.Code, scriptResult.Error.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Error resolviendo/ejecutando el convertidor dinámico del tenant para {ChipId}; se usa la decodificación nativa.",
                    device.ChipId);
            }
        }

        // E1-05: Guard clause against clock skew attacks (> 5 min future) and stale timestamps (> 7 days)
        var nowUtc = DateTime.UtcNow;
        if (ev.RecordedAt > nowUtc.AddMinutes(5))
        {
            _logger.LogWarning("Rejecting telemetry for device {ChipId}: recorded time {RecordedAt} is too far in the future (> 5 min skew).",
                device.ChipId, ev.RecordedAt);
            return Result.Failure(new Error("Ingestion.ClockSkewTooFarInFuture", "RecordedAt is too far in the future."));
        }

        bool isStaleHistorical = ev.RecordedAt < nowUtc.AddDays(-7);
        if (isStaleHistorical)
        {
            _logger.LogInformation("Telemetry for device {ChipId} has a stale timestamp {RecordedAt} (> 7 days old). Persisting historical record without updating live cache.",
                device.ChipId, ev.RecordedAt);
        }

        // 4. Update live position snapshot in Redis with out-of-order protection (skip if stale historical)
        if (ev.Position != null)
        {
            if (!isStaleHistorical)
            {
                bool updatedInCache = await _stateCache.TryUpdateLatestPositionAsync(
                    device.TenantId,
                    device.Id,
                    device.ChipId,
                    ev.Position,
                    ev.RecordedAt,
                    cancellationToken);
            }

            // 5. Store position in PostgreSQL historical table with MessageId
            await _telemetryStore.StorePositionAsync(
                device.TenantId,
                device.Id,
                ev.RecordedAt,
                ev.ReceivedAt,
                ev.Position,
                version: 1,
                source: request.Source,
                messageId: messageId,
                cancellationToken: cancellationToken);
        }

        // 5b. Monotonic state_version guard: only per-device authenticated frames may advance Redis state_version
        if (ev.NumericMetrics.TryGetValue("state_version", out double incomingStateVer))
        {
            if (!canMutateDeviceControlState || !double.IsFinite(incomingStateVer) || incomingStateVer < 1 || incomingStateVer > 1_000_000_000d)
            {
                ev.NumericMetrics.Remove("state_version");
            }
            else if (!isStaleHistorical)
            {
                bool staleState = await _stateCache.IsStaleDeviceStateVersionAsync(
                    device.TenantId,
                    device.Id,
                    (long)incomingStateVer,
                    cancellationToken);

                if (staleState)
                {
                    _logger.LogWarning(
                        "Discarding stale switch state metrics for device {ChipId} on topic '{Topic}' (state_version={StateVer} < latest).",
                        device.ChipId, request.Topic, (long)incomingStateVer);

                    var staleKeys = ev.NumericMetrics.Keys
                        .Where(k =>
                            k.StartsWith("switch_", StringComparison.OrdinalIgnoreCase) ||
                            k.StartsWith("relay", StringComparison.OrdinalIgnoreCase) ||
                            k.StartsWith("device_switch", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(k, "state_version", StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    foreach (var k in staleKeys)
                    {
                        ev.NumericMetrics.Remove(k);
                    }
                }
            }
        }

        // 6. Store numeric metrics in JSONB historical table with MessageId + Redis State Shadow
        IReadOnlyDictionary<string, double>? smartHomeDeltaMetrics = null;
        if (ev.NumericMetrics.Count > 0)
        {
            await _telemetryStore.StoreTelemetryMetricsAsync(
                device.TenantId,
                device.Id,
                ev.RecordedAt,
                ev.ReceivedAt,
                ev.NumericMetrics,
                ev.RawPayload,
                source: request.Source,
                messageId: messageId,
                cancellationToken: cancellationToken);

            if (!isStaleHistorical)
            {
                smartHomeDeltaMetrics = await _stateCache.UpdateDeviceMetricsShadowAsync(
                    device.TenantId,
                    device.Id,
                    ev.NumericMetrics,
                    ev.RecordedAt,
                    cancellationToken);
            }
        }

        // 7. Update device last seen (server-observed ReceivedAt prevents device TZ skew from causing false Offline)
        device.RecordTelemetry(ev.RecordedAt, isStaleHistorical ? null : ev.ReceivedAt);
        _deviceRepository.Update(device);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        // 7b. Atributos CLIENT (ADR-014, P1b): reflejar el ÚLTIMO valor de los campos que el EQUIPO
        //     reporta (firmware_version, imei, iccid, imsi) como atributos de ámbito
        //     Client. battery/rssi ya NO se mapean a atributos: van a telemetría.
        //     Mapeo EXACTO de las claves ya presentes en el evento canónico (ver
        //     DeviceClientAttributeMapping), sin inventar claves. Se escribe SÓLO cuando el valor
        //     CAMBIA respecto al almacenado, para no reescribir en cada trama (telemetría caliente).
        //     Corre con el tenant del DEVICE resuelto (server-side, nunca entrada del cliente) y path
        //     vacío: la RLS de device_attributes permite la escritura (tenant propio, sin recorte de
        //     subárbol), igual que telemetry_records. Es BEST-EFFORT y aislado en su propio
        //     SaveChanges: un fallo aquí NO debe perder la telemetría ya persistida.
        if (_attributeRepository != null)
        {
            try
            {
                var reported = DeviceClientAttributeMapping.Extract(ev);
                if (reported.Count > 0)
                {
                    var currentClient = await _attributeRepository.GetByDeviceAndScopeAsync(
                        device.Id, AttributeScope.Client, cancellationToken);
                    var currentMap = currentClient.ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal);

                    var changes = DeviceClientAttributeMapping.ComputeChanges(reported, currentMap);
                    if (changes.Count > 0)
                    {
                        foreach (var (key, value) in changes)
                        {
                            await _attributeRepository.UpsertAsync(
                                device.TenantId, device.Id, AttributeScope.Client, key, value, cancellationToken);
                        }

                        await _unitOfWork.SaveChangesAsync(cancellationToken);
                    }
                }
            }
            catch (Exception ex)
            {
                // Best-effort: la telemetría ya está persistida (paso 7) y NO se pierde. Pero el upsert
                // de atributos corre sobre el MISMO contexto (IUnitOfWork == ApplicationDbContext): si su
                // SaveChanges falló (23505 por carrera, 42501 por RLS…), las entidades DeviceAttribute
                // encoladas antes del fallo siguen en el change-tracker. Sin descartarlas, un SaveChanges
                // POSTERIOR del handler (p.ej. la confirmación de comando del paso 10) las reintentaría,
                // re-lanzaría el mismo error y perdería esa confirmación en silencio. Se detachan para
                // que el fallo de 7b NO contamine escrituras posteriores.
                _attributeRepository.DiscardPendingChanges();
                _logger.LogWarning(ex, "No se pudieron actualizar los atributos CLIENT de {ChipId}", device.ChipId);
            }

            // 7c. Sincronización de temporizadores reportada por el dispositivo (exige identidad autenticada por dispositivo + validación canónica)
            if (canMutateDeviceControlState &&
                ev.Attributes.TryGetValue("timers_sync_json", out var syncedTimersJson) &&
                !string.IsNullOrWhiteSpace(syncedTimersJson))
            {
                try
                {
                    var parsedTimers = System.Text.Json.JsonSerializer.Deserialize<List<Devices.Commands.DeviceTimerItemDto>>(
                        syncedTimersJson,
                        Devices.Commands.DeviceTimersJsonSettings.SerializerOptions);

                    if (parsedTimers is not null)
                    {
                        var normalizedTimersRes = Devices.Commands.UpsertDeviceTimersCommandHandler.ValidateAndNormalizeList(parsedTimers);
                        if (normalizedTimersRes.IsSuccess)
                        {
                            string canonicalTimers = System.Text.Json.JsonSerializer.Serialize(
                                normalizedTimersRes.Value,
                                Devices.Commands.DeviceTimersJsonSettings.SerializerOptions);

                            await _attributeRepository.UpsertAsync(
                                device.TenantId,
                                device.Id,
                                AttributeScope.Shared,
                                Devices.Commands.DeviceTimersJsonSettings.SharedAttributeKey,
                                canonicalTimers,
                                cancellationToken);

                            await _unitOfWork.SaveChangesAsync(cancellationToken);

                            if (_notificationService is not null)
                            {
                                await _notificationService.NotifyDeviceAlertAsync(
                                    device.TenantId,
                                    device.Id,
                                    device.ChipId,
                                    "TIMERS_UPDATED",
                                    canonicalTimers,
                                    DateTime.UtcNow,
                                    cancellationToken);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _attributeRepository.DiscardPendingChanges();
                    _logger.LogWarning(ex, "No se pudo sincronizar timers_json reportado por {ChipId}", device.ChipId);
                }
            }
        }

        // 8. Real-time fleet notifications (SignalR stream) + Smart Home Delta Push (Report State / ChangeReport)
        if (_smartHomeStateReporter is not null &&
            smartHomeDeltaMetrics is { Count: > 0 } &&
            HasSmartHomeRelevantDelta(smartHomeDeltaMetrics))
        {
            try
            {
                await _smartHomeStateReporter.ReportStateDeltaAsync(
                    device.TenantId,
                    device.Id,
                    smartHomeDeltaMetrics,
                    isOnline: true,
                    causeType: "PHYSICAL_INTERACTION",
                    cancellationToken: cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Best-effort SmartHome state delta push failed for device {ChipId}", device.ChipId);
            }
        }

        if (_notificationService != null)
        {
            try
            {
                if (ev.Position != null)
                {
                    await _notificationService.NotifyPositionUpdatedAsync(
                        device.TenantId,
                        device.Id,
                        device.ChipId,
                        device.Name,
                        ev.Position.Latitude,
                        ev.Position.Longitude,
                        ev.Position.SpeedKph,
                        ev.Position.Heading,
                        ev.RecordedAt,
                        cancellationToken);
                }

                if (ev.NumericMetrics.Count > 0)
                {
                    await _notificationService.NotifyTelemetryReceivedAsync(
                        device.TenantId,
                        device.Id,
                        device.ChipId,
                        ev.NumericMetrics,
                        ev.RecordedAt,
                        cancellationToken);
                }

                // 8b. Alertas de telemetría (SOS, impacto, vuelco, alarmas de protocolo)
                string? detectedAlertType = null;
                string? alertMessage = null;

                if (ev.Attributes.TryGetValue("emergency", out var em) && em.Equals("true", StringComparison.OrdinalIgnoreCase))
                {
                    detectedAlertType = "SOS";
                    alertMessage = $"Alerta de Emergencia / SOS activada en {device.Name} ({device.ChipId})";
                }
                else if (ev.Attributes.TryGetValue("impact_detected", out var imp) && imp.Equals("true", StringComparison.OrdinalIgnoreCase))
                {
                    detectedAlertType = "Impact";
                    alertMessage = $"Impacto o colisión detectada en {device.Name} ({device.ChipId})";
                }
                else if (ev.Attributes.TryGetValue("rollover_detected", out var roll) && roll.Equals("true", StringComparison.OrdinalIgnoreCase))
                {
                    detectedAlertType = "Rollover";
                    alertMessage = $"Vuelco detectado en {device.Name} ({device.ChipId})";
                }
                else if (ev.Attributes.TryGetValue("alarm_code", out var ac) && !string.IsNullOrWhiteSpace(ac))
                {
                    detectedAlertType = $"Alarm_{ac}";
                    alertMessage = $"Alarma de hardware [{ac}] recibida en {device.Name} ({device.ChipId})";
                }

                if (detectedAlertType != null && alertMessage != null)
                {
                    await _notificationService.NotifyDeviceAlertAsync(
                        device.TenantId,
                        device.Id,
                        device.ChipId,
                        detectedAlertType,
                        alertMessage,
                        ev.RecordedAt,
                        cancellationToken);

                    if (_auditLogRepository != null)
                    {
                        var alertLog = new Domain.Entities.AuditLog(
                            id: Guid.NewGuid(),
                            tenantId: device.TenantId,
                            userId: null,
                            username: device.ChipId,
                            action: $"DeviceAlert.{detectedAlertType}",
                            details: alertMessage,
                            ipAddress: null,
                            userAgent: "IoT.Telemetry");

                        await _auditLogRepository.AddAsync(alertLog, cancellationToken);
                        await _unitOfWork.SaveChangesAsync(cancellationToken);
                    }

                    if (_webhookDispatcher != null)
                    {
                        await _webhookDispatcher.DispatchAsync(
                            device.TenantId,
                            $"device.alert.{detectedAlertType.ToLowerInvariant()}",
                            new
                            {
                                deviceId = device.Id,
                                chipId = device.ChipId,
                                name = device.Name,
                                alertType = detectedAlertType,
                                message = alertMessage,
                                recordedAt = ev.RecordedAt,
                                position = ev.Position == null ? null : new
                                {
                                    latitude = ev.Position.Latitude,
                                    longitude = ev.Position.Longitude,
                                    speedKph = ev.Position.SpeedKph
                                }
                            },
                            cancellationToken);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to broadcast notification for device {ChipId}", device.ChipId);
            }
        }

        // 9. Procesamiento de reportes y callbacks OTA emitidos por dispositivos MQTT.
        //    Un reporte OTA CAMBIA el estado de la campaña (la marca completada o fallida),
        //    así que sólo se acepta de una conexión cuya identidad esté AUTENTICADA por el
        //    transporte (ApiKey por dispositivo) y que coincida con el equipo resuelto. Con
        //    una credencial global de bootstrap cualquiera podría cerrar la OTA de otro.
        //    Se pasa el payload YA REDACTADO, no el original.
        if (_firmwareOtaService != null &&
            ev.Attributes.TryGetValue("packet_type", out var pktType) &&
            pktType == "ota_event" &&
            ev.Attributes.TryGetValue("ota_action", out var otaAction))
        {
            bool identityAuthenticated =
                !string.IsNullOrWhiteSpace(request.TransportDeviceIdentifier) &&
                string.Equals(request.TransportDeviceIdentifier, device.ChipId, StringComparison.OrdinalIgnoreCase);

            if (!identityAuthenticated)
            {
                _logger.LogWarning(
                    "Reporte OTA de '{ChipId}' descartado: la conexión no está autenticada por dispositivo.",
                    device.ChipId);
            }
            else
            {
                try
                {
                    await _firmwareOtaService.HandleDeviceOtaReportAsync(
                        chipId: device.ChipId,
                        otaAction: otaAction,
                        payloadJson: ev.RawPayload,
                        cancellationToken: cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error procesando reporte OTA de {ChipId}", device.ChipId);
                }
            }
        }

        // 10. Correlación determinística de ACK de comandos MQTT (devices/{chipId}/commands/ack) y respuestas de terminal TCP
        //     Exige sesión autenticada del dispositivo para impedir forja de confirmaciones desde HTTP anónimo o bootstrap.
        if (canMutateDeviceControlState &&
            _commandRepository != null &&
            ev.Attributes.TryGetValue("ack_command_id", out var ackCommandIdRaw) &&
            !string.IsNullOrWhiteSpace(ackCommandIdRaw))
        {
            try
            {
                DeviceCommand? ackCmd = null;
                if (Guid.TryParse(ackCommandIdRaw, out var parsedAckGuid) && parsedAckGuid != Guid.Empty)
                {
                    ackCmd = await _commandRepository.GetByIdAsync(parsedAckGuid, cancellationToken);
                }

                if (ackCmd is null)
                {
                    ackCmd = await _commandRepository.GetByClientRequestIdAsync(device.TenantId, ackCommandIdRaw, cancellationToken);
                }

                if (ackCmd is not null && ackCmd.TenantId == device.TenantId && ackCmd.DeviceId == device.Id)
                {
                    string ackStatus = (ev.Attributes.TryGetValue("ack_status", out var s) ? s : "APPLIED").Trim().ToLowerInvariant();
                    bool isDupAck = ev.Attributes.TryGetValue("ack_duplicate", out var d) && d.Equals("true", StringComparison.OrdinalIgnoreCase);
                    string safeAckJson = EnsureJsonDocumentString(ev.RawPayload);

                    if (ackStatus is "stale_rejected" or "failed" or "rejected" or "error")
                    {
                        string errMsg = ev.Attributes.TryGetValue("ack_error", out var err) && !string.IsNullOrWhiteSpace(err)
                            ? err
                            : (ackStatus == "stale_rejected"
                                ? "Stale command sequence rejected by device."
                                : "Command execution failed on device.");

                        ackCmd.Fail(errMsg);
                    }
                    else if (ackStatus is "delivered" or "accepted" or "received")
                    {
                        ackCmd.MarkAsDelivered(safeAckJson);
                    }
                    else if (!(isDupAck && ackCmd.Status == CommandStatus.Confirmed))
                    {
                        ackCmd.Confirm(safeAckJson);
                    }

                    _commandRepository.Update(ackCmd);
                    await _unitOfWork.SaveChangesAsync(cancellationToken);

                    if (_notificationService != null)
                    {
                        await _notificationService.NotifyCommandStatusUpdatedAsync(
                            device.TenantId,
                            device.Id,
                            ackCmd.Id,
                            ackCmd.Status.ToString(),
                            ackCmd.ResultJson ?? ackCmd.ErrorMessage,
                            DateTime.UtcNow,
                            cancellationToken);
                    }

                    _logger.LogInformation("Comando {CommandId} de {ChipId} correlacionado vía MQTT ACK ({Status}).",
                        ackCmd.Id, device.ChipId, ackCmd.Status);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error correlacionando ACK MQTT de comando {AckId} para {ChipId}", ackCommandIdRaw, device.ChipId);
            }
        }
        else if (canAcknowledgeDeviceCommands &&
            _commandRepository != null &&
            ev.Attributes.TryGetValue("command_response", out var cmdResponse) &&
            !string.IsNullOrWhiteSpace(cmdResponse))
        {
            try
            {
                var pendingCommands = await _commandRepository.GetPendingCommandsByDeviceAsync(device.Id, cancellationToken);
                var latestPending = pendingCommands.FirstOrDefault(c => c.Status == CommandStatus.Sent || c.Status == CommandStatus.Pending);
                if (latestPending != null)
                {
                    string safeRespJson = EnsureJsonDocumentString(cmdResponse);
                    latestPending.Confirm(safeRespJson);
                    _commandRepository.Update(latestPending);
                    await _unitOfWork.SaveChangesAsync(cancellationToken);

                    if (_notificationService != null)
                    {
                        await _notificationService.NotifyCommandStatusUpdatedAsync(
                            device.TenantId,
                            device.Id,
                            latestPending.Id,
                            latestPending.Status.ToString(),
                            cmdResponse,
                            DateTime.UtcNow,
                            cancellationToken);
                    }
                    _logger.LogInformation("Comando {CommandId} de {ChipId} confirmado por respuesta de terminal: {Resp}",
                        latestPending.Id, device.ChipId, cmdResponse);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error correlacionando respuesta de comando para {ChipId}", device.ChipId);
            }
        }

        _logger.LogInformation("Telemetry processed successfully for device {ChipId} on topic '{Topic}'", device.ChipId, request.Topic);
        return Result.Success();
        }
        finally
        {
            Common.Observability.IoTMetrics.TelemetryIngestionDuration.Record(stopwatch.Elapsed.TotalMilliseconds);
        }
    }

    /// <summary>
    /// Resuelve el <see cref="IoT.Protocols.Contracts.IProtocolConnector"/> del convertidor dinámico
    /// del tenant, probando claves de perfil candidatas en orden hasta encontrar un script habilitado:
    ///   1. el hint de transporte (p.ej. "TCP-QUECLINK", "MQTT", "HTTP"), si viene informado;
    ///   2. el ProfileId del perfil que el registro asocia al tópico del mensaje.
    /// La primera coincidencia gana. Devuelve null si el tenant no personaliza ninguno de esos perfiles.
    /// </summary>
    private async Task<IoT.Protocols.Contracts.IProtocolConnector?> ResolveTenantUplinkConnectorAsync(
        Guid tenantId, IngestTelemetryCommand request, CancellationToken ct)
    {
        if (_converterResolver == null) return null;

        if (!string.IsNullOrWhiteSpace(request.TransportProtocol))
        {
            var byTransport = await _converterResolver.ResolveUplinkConnectorAsync(tenantId, request.TransportProtocol!, ct);
            if (byTransport != null) return byTransport;
        }

        var profileId = _protocolRegistry?.FindProfileForTopic(request.Topic)?.ProfileId;
        if (!string.IsNullOrWhiteSpace(profileId))
        {
            var byProfile = await _converterResolver.ResolveUplinkConnectorAsync(tenantId, profileId!, ct);
            if (byProfile != null) return byProfile;
        }

        return null;
    }

    /// <summary>
    /// Identificadores que NO son un dispositivo: marcadores de relleno que los adaptadores
    /// usan cuando no logran extraer la identidad. Tratarlos como ChipId creaba equipos
    /// fantasma y una fila de auditoría por trama.
    /// </summary>
    private static bool IsPlaceholderIdentifier(string identifier) =>
        identifier.Equals("unknown-device", StringComparison.OrdinalIgnoreCase) ||
        identifier.Equals("unknown", StringComparison.OrdinalIgnoreCase) ||
        identifier.Equals("unidentified", StringComparison.OrdinalIgnoreCase) ||
        // Rellenos que fabrican los adaptadores cuando el payload no trae identidad: sin
        // reconocerlos aquí, una trama sin identidad de transporte (credencial de bootstrap o
        // modo anónimo) recorría todo el pipeline hasta resolver un equipo inexistente y
        // escribir una fila de AuditLog por trama (LOW-3). Reconocidos, se descartan temprano.
        identifier.Equals("MQTTV5-DEVICE", StringComparison.OrdinalIgnoreCase) ||
        identifier.Equals("TICKET-VALIDATOR-UNKNOWN", StringComparison.OrdinalIgnoreCase) ||
        identifier.Equals("UNKNOWN-OTA-DEVICE", StringComparison.OrdinalIgnoreCase);

    private static string ComputeCryptographicMessageId(string deviceId, DateTime recordedAt, string? rawPayload)
    {
        string raw = $"{deviceId}:{recordedAt.Ticks}:{rawPayload ?? string.Empty}";
        byte[] bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string NormalizeTopicForMetrics(string? topic)
    {
        if (string.IsNullOrWhiteSpace(topic)) return "empty";
        var t = topic.Trim('/');
        if (t.StartsWith("devices/", StringComparison.OrdinalIgnoreCase))
        {
            if (t.EndsWith("/telemetry", StringComparison.OrdinalIgnoreCase)) return "devices/+/telemetry";
            if (t.EndsWith("/events", StringComparison.OrdinalIgnoreCase) || t.EndsWith("/event", StringComparison.OrdinalIgnoreCase)) return "devices/+/events";
            if (t.EndsWith("/ack", StringComparison.OrdinalIgnoreCase) || t.EndsWith("/status", StringComparison.OrdinalIgnoreCase)) return "devices/+/status";
            if (t.EndsWith("/report", StringComparison.OrdinalIgnoreCase)) return "devices/+/report";
            return "devices/+";
        }
        if (t.StartsWith("telemetry/", StringComparison.OrdinalIgnoreCase)) return "telemetry/+";
        if (t.StartsWith("event/", StringComparison.OrdinalIgnoreCase) || t.StartsWith("events/", StringComparison.OrdinalIgnoreCase)) return "event/+";
        if (t.StartsWith("ota/", StringComparison.OrdinalIgnoreCase)) return "ota/+";
        if (t.StartsWith("webhook/", StringComparison.OrdinalIgnoreCase)) return "webhook/+";
        if (t.Equals("telemetry", StringComparison.OrdinalIgnoreCase)) return "telemetry";
        return "other";
    }

    private static string NormalizeSourceForMetrics(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return "unknown";
        var s = source.Trim().ToLowerInvariant();
        if (s.StartsWith("webhook:", StringComparison.Ordinal)) return "webhook";
        if (s.StartsWith("tcp-", StringComparison.Ordinal)) return s.Length <= 24 ? s : "tcp";
        return s switch
        {
            "http" or "mqtt" or "external_mqtt" or "real" or "tcp" or "simulated" or "simulator" or "worker" => s,
            _ => "other"
        };
    }

    private static bool HasSmartHomeRelevantDelta(IReadOnlyDictionary<string, double> deltaMetrics)
    {
        foreach (var key in deltaMetrics.Keys)
        {
            if (key.StartsWith("switch_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("relay", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("device_switch", StringComparison.OrdinalIgnoreCase) ||
                key.EndsWith("_state_binary", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "temperature", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "gas_level", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "level_percent", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "power", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static string EnsureJsonDocumentString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "{}";
        }

        string trimmed = raw.Trim();
        try
        {
            using var _ = System.Text.Json.JsonDocument.Parse(trimmed);
            return trimmed;
        }
        catch (System.Text.Json.JsonException)
        {
            return System.Text.Json.JsonSerializer.Serialize(new { text = trimmed });
        }
    }
}
