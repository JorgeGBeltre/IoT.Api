using System.Text.Json;
using IoT.Application.Common.Interfaces;
using IoT.Domain.Common;
using IoT.Domain.Entities;
using IoT.Domain.Repositories;
using MediatR;
using Microsoft.Extensions.Logging;

namespace IoT.Application.Commands.Commands;

public sealed record SendCommandToDeviceCommand(
    Guid TenantId,
    Guid DeviceId,
    string CommandName,
    string? PayloadJson = null,
    string RequestedBy = "Admin",
    string? ClientRequestId = null,
    bool AllowOfflineQueueing = true) : IRequest<Result<Guid>>;

public sealed class SendCommandToDeviceCommandHandler : IRequestHandler<SendCommandToDeviceCommand, Result<Guid>>
{
    private readonly IDeviceRepository _deviceRepository;
    private readonly IDeviceCommandRepository _commandRepository;
    private readonly IMqttPublisher _mqttPublisher;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILogger<SendCommandToDeviceCommandHandler> _logger;
    private readonly IoT.Protocols.Routing.ITopicRoutingService? _topicRoutingService;
    private readonly ITcpCommandGateway? _tcpCommandGateway;
    private readonly IMqttClientMap? _mqttClientMap;
    private readonly ICommandSequenceGenerator? _sequenceGenerator;

    public SendCommandToDeviceCommandHandler(
        IDeviceRepository deviceRepository,
        IDeviceCommandRepository commandRepository,
        IMqttPublisher mqttPublisher,
        IUnitOfWork unitOfWork,
        ILogger<SendCommandToDeviceCommandHandler> logger,
        IoT.Protocols.Routing.ITopicRoutingService? topicRoutingService = null,
        ITcpCommandGateway? tcpCommandGateway = null,
        IMqttClientMap? mqttClientMap = null,
        ICommandSequenceGenerator? sequenceGenerator = null)
    {
        _deviceRepository = deviceRepository;
        _commandRepository = commandRepository;
        _mqttPublisher = mqttPublisher;
        _unitOfWork = unitOfWork;
        _logger = logger;
        _topicRoutingService = topicRoutingService;
        _tcpCommandGateway = tcpCommandGateway;
        _mqttClientMap = mqttClientMap;
        _sequenceGenerator = sequenceGenerator;
    }

    public async Task<Result<Guid>> Handle(SendCommandToDeviceCommand request, CancellationToken cancellationToken)
    {
        string trimmedCmdName = request.CommandName?.Trim() ?? string.Empty;
        if (IsReservedManagementCommand(trimmedCmdName, request.PayloadJson))
        {
            return Result<Guid>.Failure(new Error(
                "Command.ReservedManagementAction",
                "Administrative Wi-Fi, timer schedule, and account unlink operations must use their dedicated device management endpoints."));
        }

        // 1. Idempotency Check (E5-01) — verify target DeviceId and CommandName match
        if (!string.IsNullOrWhiteSpace(request.ClientRequestId))
        {
            var existing = await _commandRepository.GetByClientRequestIdAsync(request.TenantId, request.ClientRequestId, cancellationToken);
            if (existing is not null)
            {
                if (existing.DeviceId != request.DeviceId ||
                    !string.Equals(existing.CommandName, trimmedCmdName, StringComparison.OrdinalIgnoreCase))
                {
                    return Result<Guid>.Failure(new Error(
                        "Command.ClientRequestIdConflict",
                        "The supplied ClientRequestId is already bound to a different device or command."));
                }

                _logger.LogInformation("Idempotent command dispatch detected for ClientRequestId {ClientRequestId}: returning existing command {CommandId} (Status: {Status})",
                    request.ClientRequestId, existing.Id, existing.Status);
                return Result<Guid>.Success(existing.Id);
            }
        }

        // 2. Load device and verify tenant ownership
        var device = await _deviceRepository.GetByIdAsync(request.DeviceId, cancellationToken);
        if (device is null || device.TenantId != request.TenantId)
        {
            return Result<Guid>.Failure(new Error("Device.NotFound", $"Device '{request.DeviceId}' was not found."));
        }

        // 3. E5-02: Device AdminStatus & OperationalStatus validation
        if (device.AdminStatus != IoT.Domain.Enums.DeviceAdminStatus.Active)
        {
            return Result<Guid>.Failure(new Error("Device.Suspended",
                $"Device '{device.Id}' has administrative status '{device.AdminStatus}' and cannot receive commands."));
        }

        if (device.OperationalStatus == IoT.Domain.Enums.DeviceOperationalStatus.Error)
        {
            return Result<Guid>.Failure(new Error("Device.InErrorState",
                $"Device '{device.Id}' is currently in Error status and cannot safely execute commands."));
        }

        if (device.OperationalStatus == IoT.Domain.Enums.DeviceOperationalStatus.Offline)
        {
            if (_mqttClientMap != null)
            {
                var activeClientId = await _mqttClientMap.GetClientIdAsync(device.ChipId, cancellationToken);
                if (!string.IsNullOrWhiteSpace(activeClientId))
                {
                    _logger.LogInformation("Device {DeviceId} ({ChipId}) has active MQTT session {ClientId}; healing presence to Online.",
                        device.Id, device.ChipId, activeClientId);
                    device.RecordHeartbeat(DateTime.UtcNow);
                    _deviceRepository.Update(device);
                }
            }

            if (device.OperationalStatus == IoT.Domain.Enums.DeviceOperationalStatus.Offline && !request.AllowOfflineQueueing)
            {
                return Result<Guid>.Failure(new Error("Device.Offline",
                    $"Device '{device.Id}' is currently Offline. Enable AllowOfflineQueueing to queue for later delivery."));
            }
        }

        // 4. Create Command entity (redact secrets & ensure valid JSONB text before PostgreSQL persistence)
        string? storedPayloadJson = request.PayloadJson is null
            ? null
            : Ingestion.Commands.IngestTelemetryCommandHandler.EnsureJsonDocumentString(
                IoT.Protocols.Security.TelemetryRedaction.RedactPayload(request.PayloadJson));

        var commandResult = DeviceCommand.Create(
            request.TenantId,
            device.Id,
            trimmedCmdName,
            storedPayloadJson,
            request.RequestedBy,
            request.ClientRequestId);

        if (commandResult.IsFailure)
        {
            return Result<Guid>.Failure(commandResult.Error);
        }

        var command = commandResult.Value;
        await _commandRepository.AddAsync(command, cancellationToken);

        // 5. Check if device is connected via TCP binary gateway (ADR-007).
        // Devices authenticated via per-device MQTT ApiKey must NEVER dispatch downlink commands over
        // unauthenticated IMEI-only TCP sockets (prevents cross-protocol ChipId command hijack).
        if (!device.HasMqttApiKey && _tcpCommandGateway != null && _tcpCommandGateway.IsConnected(device.ChipId))
        {
            try
            {
                bool tcpSent = await _tcpCommandGateway.SendCommandAsync(device.ChipId, trimmedCmdName, cancellationToken);
                if (tcpSent)
                {
                    command.MarkAsSent();
                    Common.Observability.IoTMetrics.CommandsDispatchedCounter.Add(1,
                        new KeyValuePair<string, object?>("transport", "tcp"),
                        new KeyValuePair<string, object?>("command", NormalizeCommandForMetrics(trimmedCmdName)));

                    await _unitOfWork.SaveChangesAsync(cancellationToken);
                    return Result<Guid>.Success(command.Id);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to send command over active TCP socket for device {ChipId}, attempting MQTT fallback.", device.ChipId);
            }
        }

        // 6. Prepare MQTT command envelope with monotonic sequence, correlation, and response topic
        long sequence = _sequenceGenerator is not null
            ? await _sequenceGenerator.NextSequenceAsync(device.Id, cancellationToken)
            : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        string responseTopic = $"devices/{device.ChipId}/commands/ack";
        DateTime sentAtUtc = DateTime.UtcNow;
        var envelope = new
        {
            commandId = command.Id,
            command_id = command.Id,
            client_request_id = request.ClientRequestId,
            deviceId = device.ChipId,
            command = trimmedCmdName,
            payload = request.PayloadJson,
            sequence,
            response_topic = responseTopic,
            timestamp = sentAtUtc.ToString("O"),
            sent_at = sentAtUtc
        };

        // E3-02: Central topic routing factory
        string topic = _topicRoutingService?.BuildCommandTopic(device.Model, device.ChipId, device.TenantId)
            ?? $"devices/{device.ChipId}/commands";

        uint expirySeconds = (uint)(_topicRoutingService?.GetDefaultCommandExpiry(device.Model).TotalSeconds ?? 300);

        // El envelope genérico vale para los dispositivos de la plataforma, pero algunos firmwares
        // (p.ej. Toour/Fligo) sólo entienden su propio formato {"EventType":...}; su CommandParser
        // descarta cualquier otra cosa. Para relés/switches (commands/{chipId}), envolvemos el token
        // canónico ("switch1:off", "all:on", etc.) en un sobre JSON estructurado con commandId,
        // desiredState y sequence monótona para garantizar idempotencia y rechazo de comandos viejos.
        string? profilePayload = _topicRoutingService?.BuildCommandPayload(device.Model, trimmedCmdName, request.PayloadJson);
        string serializedEnvelope;
        if (profilePayload is null)
        {
            serializedEnvelope = JsonSerializer.Serialize(envelope);
        }
        else if (profilePayload.TrimStart().StartsWith('{'))
        {
            serializedEnvelope = profilePayload;
        }
        else if (topic.StartsWith("commands/", StringComparison.OrdinalIgnoreCase))
        {
            serializedEnvelope = BuildStructuredSwitchEnvelope(
                command.Id,
                device.ChipId,
                trimmedCmdName,
                profilePayload,
                sequence,
                responseTopic,
                sentAtUtc);
        }
        else
        {
            serializedEnvelope = profilePayload;
        }

        try
        {
            var publishOptions = new MqttPublishOptions
            {
                Qos = 1,
                Retain = false,
                MessageExpiryInterval = expirySeconds,
                ContentType = "application/json",
                ResponseTopic = responseTopic,
                CorrelationData = System.Text.Encoding.UTF8.GetBytes(command.Id.ToString()),
                UserProperties = new Dictionary<string, string>
                {
                    ["command_id"] = command.Id.ToString(),
                    ["sequence"] = sequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["tenant_id"] = request.TenantId.ToString(),
                    ["client_request_id"] = request.ClientRequestId ?? string.Empty
                }
            };

            await _mqttPublisher.PublishAsync(topic, serializedEnvelope, publishOptions, cancellationToken);
            command.MarkAsSent();
            Common.Observability.IoTMetrics.CommandsDispatchedCounter.Add(1,
                new KeyValuePair<string, object?>("transport", "mqtt"),
                new KeyValuePair<string, object?>("command", NormalizeCommandForMetrics(request.CommandName)));

            _logger.LogInformation("Dispatched command {CommandName} ({CommandId}, seq={Sequence}) to MQTT topic {Topic} (expiry: {Expiry}s)",
                request.CommandName, command.Id, sequence, topic, expirySeconds);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to publish MQTT command {CommandId} to topic {Topic}", command.Id, topic);
            command.Fail($"MQTT dispatch failed: {ex.Message}");
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return Result<Guid>.Success(command.Id);
    }

    private static bool IsReservedManagementCommand(string commandName, string? payloadJson)
    {
        if (commandName.Equals("set_wifi", StringComparison.OrdinalIgnoreCase) ||
            commandName.Equals("set_timers", StringComparison.OrdinalIgnoreCase) ||
            commandName.Equals("timers", StringComparison.OrdinalIgnoreCase) ||
            commandName.Equals("unlink_account", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(payloadJson) && payloadJson.TrimStart().StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(payloadJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("action", out var actProp) &&
                    actProp.ValueKind == JsonValueKind.String)
                {
                    var act = actProp.GetString();
                    if (string.Equals(act, "set_wifi", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(act, "set_timers", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(act, "unlink_account", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            catch (JsonException)
            {
                // Non-JSON payload handled downstream
            }
        }

        return false;
    }

    private static string NormalizeCommandForMetrics(string? commandName)
    {
        if (string.IsNullOrWhiteSpace(commandName)) return "unknown";
        var normalized = commandName.Trim().ToUpperInvariant();
        return normalized switch
        {
            "SET_POWER" or "SET_RELAY_STATE" or "SET_POWER_ALL" or "SWITCH" or "TOGGLE" or "PULSE" => normalized,
            "REBOOT" or "FACTORY_RESET" or "STATUS" or "SET_WIFI" or "SET_TIMERS" or "IMMOBILIZE" => normalized,
            _ => "CUSTOM"
        };
    }

    private static string BuildStructuredSwitchEnvelope(
        Guid commandId,
        string chipId,
        string commandName,
        string canonicalCommand,
        long sequence,
        string responseTopic,
        DateTime sentAtUtc)
    {
        int channel = 1;
        bool? desiredState = null;
        string action = commandName;

        if (canonicalCommand.StartsWith("switch", StringComparison.OrdinalIgnoreCase))
        {
            int colon = canonicalCommand.IndexOf(':');
            if (colon > 6 && int.TryParse(canonicalCommand.AsSpan(6, colon - 6), out int parsedCh) && parsedCh is >= 1 and <= 16)
            {
                channel = parsedCh;
            }
            if (colon >= 0 && colon + 1 < canonicalCommand.Length)
            {
                string statePart = canonicalCommand[(colon + 1)..];
                if (statePart == "on") desiredState = true;
                else if (statePart == "off") desiredState = false;
            }
            action = "SET_POWER";
        }
        else if (canonicalCommand.StartsWith("all:", StringComparison.OrdinalIgnoreCase))
        {
            channel = 0;
            desiredState = canonicalCommand.EndsWith(":on", StringComparison.OrdinalIgnoreCase);
            action = "SET_POWER_ALL";
        }

        var payload = new Dictionary<string, object?>
        {
            ["commandId"] = commandId.ToString(),
            ["command_id"] = commandId.ToString(),
            ["deviceId"] = chipId,
            ["action"] = action,
            ["channel"] = channel,
            ["command"] = canonicalCommand,
            ["sequence"] = sequence,
            ["response_topic"] = responseTopic,
            ["timestamp"] = sentAtUtc.ToString("O")
        };

        if (desiredState.HasValue)
        {
            payload["desiredState"] = desiredState.Value;
        }

        return JsonSerializer.Serialize(payload);
    }
}
