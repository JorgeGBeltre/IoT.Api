using System.Globalization;
using System.Text.Json;
using IoT.Application.Commands.Commands;
using IoT.Application.Common.Interfaces;
using IoT.Application.Devices.Dtos;
using IoT.Domain.Entities;
using IoT.Domain.Enums;
using IoT.Domain.Repositories;
using MediatR;
using Microsoft.Extensions.Logging;

namespace IoT.Application.SmartHome;

public static class SmartHomeEndpointMapper
{
    public static bool TryParseEndpointId(string? rawEndpointId, out Guid deviceId, out int? channel)
    {
        deviceId = Guid.Empty;
        channel = null;
        if (string.IsNullOrWhiteSpace(rawEndpointId))
        {
            return false;
        }

        string trimmed = rawEndpointId.Trim();
        int idx = trimmed.IndexOf(":ch:", StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return Guid.TryParse(trimmed, out deviceId) && deviceId != Guid.Empty;
        }

        string guidPart = trimmed[..idx];
        string chPart = trimmed[(idx + 4)..];
        if (!Guid.TryParse(guidPart, out deviceId) ||
            deviceId == Guid.Empty ||
            !int.TryParse(chPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCh) ||
            parsedCh is < 1 or > 16)
        {
            deviceId = Guid.Empty;
            return false;
        }

        channel = parsedCh;
        return true;
    }

    public static string BuildEndpointId(Guid deviceId, int? channel)
        => channel is int ch and >= 1 ? $"{deviceId:D}:ch:{ch}" : deviceId.ToString("D");

    /// <summary>
    /// Proyecta un <see cref="Device"/> a sus endpoints domóticos aplicando la política Fail-Closed:
    /// jamás expone rastreadores GPS (que incluyen corte de combustible <c>IMMOBILIZE</c>) ni validadores
    /// de transporte público (<c>Toour</c>/<c>Fligo</c>), salvo opt-in explícito para relés dedicados sin GPS.
    /// </summary>
    public static IReadOnlyList<SmartHomeEndpointDescriptor> ProjectDeviceEndpoints(
        Device device,
        IReadOnlyList<DeviceAttribute>? attributes,
        IReadOnlyDictionary<string, double>? latestMetrics)
    {
        if (device.AdminStatus != DeviceAdminStatus.Active)
        {
            return Array.Empty<SmartHomeEndpointDescriptor>();
        }

        if (IsSmartHomeDisabledByAttribute(attributes))
        {
            return Array.Empty<SmartHomeEndpointDescriptor>();
        }

        string modelLower = (device.Model ?? string.Empty).ToLowerInvariant();
        bool hasGps = device.HasCapability(CapabilityType.Gps) ||
                      modelLower.Contains("gps", StringComparison.Ordinal) ||
                      modelLower.Contains("gt06", StringComparison.Ordinal) ||
                      modelLower.Contains("gv50", StringComparison.Ordinal) ||
                      modelLower.Contains("coban", StringComparison.Ordinal) ||
                      modelLower.Contains("istartek", StringComparison.Ordinal) ||
                      modelLower.Contains("jointech", StringComparison.Ordinal) ||
                      modelLower.Contains("mictrack", StringComparison.Ordinal);

        bool isTransitValidator = device.HasCapability(CapabilityType.NfcTicket) ||
                                  device.HasCapability(CapabilityType.QrReader) ||
                                  modelLower.Contains("toour", StringComparison.Ordinal) ||
                                  modelLower.Contains("fligo", StringComparison.Ordinal) ||
                                  modelLower.Contains("validator", StringComparison.Ordinal);

        if (hasGps || isTransitValidator)
        {
            return Array.Empty<SmartHomeEndpointDescriptor>();
        }

        bool isSwitch = device.HasCapability(CapabilityType.Switch) ||
                        modelLower.Contains("relay", StringComparison.Ordinal) ||
                        modelLower.Contains("switch", StringComparison.Ordinal) ||
                        modelLower.Contains("plug", StringComparison.Ordinal);

        int? baseChannels = isSwitch ? SwitchChannelCountResolver.Resolve(device, latestMetrics) : null;
        var projectedAttrs = DeviceAttributeProjection.Resolve(device, attributes, baseChannels);
        string manufacturer = DeviceAttributeProjection.SanitizeManufacturer(device.Manufacturer);
        string modelName = string.IsNullOrWhiteSpace(device.Model) ? "IoT Device" : device.Model.Trim();

        if (isSwitch)
        {
            int channelCount = Math.Clamp(projectedAttrs.ChannelCount ?? 1, 1, 16);
            var applianceKind = MapDisplayAsToApplianceKind(projectedAttrs.DisplayAs);
            var traits = new List<SmartHomeTrait> { SmartHomeTrait.OnOff };
            if (latestMetrics is not null &&
                (latestMetrics.ContainsKey("power") || latestMetrics.ContainsKey("powerWatts") || latestMetrics.ContainsKey("active_power")))
            {
                traits.Add(SmartHomeTrait.PowerSensor);
            }

            if (channelCount == 1)
            {
                return new[]
                {
                    new SmartHomeEndpointDescriptor(
                        EndpointId: BuildEndpointId(device.Id, null),
                        DeviceId: device.Id,
                        Channel: null,
                        DisplayName: device.Name,
                        RoomHint: projectedAttrs.Room,
                        Manufacturer: manufacturer,
                        Model: modelName,
                        FirmwareVersion: projectedAttrs.FirmwareVersion,
                        ApplianceKind: applianceKind,
                        Traits: traits)
                };
            }

            var customLabels = ParseChannelLabels(attributes);
            var subEndpoints = new List<SmartHomeEndpointDescriptor>(channelCount);
            for (int ch = 1; ch <= channelCount; ch++)
            {
                string channelName = customLabels.TryGetValue(ch, out var custom) && !string.IsNullOrWhiteSpace(custom)
                    ? custom.Trim()
                    : $"{device.Name} {ch}";

                subEndpoints.Add(new SmartHomeEndpointDescriptor(
                    EndpointId: BuildEndpointId(device.Id, ch),
                    DeviceId: device.Id,
                    Channel: ch,
                    DisplayName: channelName,
                    RoomHint: projectedAttrs.Room,
                    Manufacturer: manufacturer,
                    Model: modelName,
                    FirmwareVersion: projectedAttrs.FirmwareVersion,
                    ApplianceKind: applianceKind,
                    Traits: traits));
            }

            return subEndpoints;
        }

        bool isReadOnlySensor = device.HasCapability(CapabilityType.Temperature) ||
                                device.HasCapability(CapabilityType.LevelTelemetry) ||
                                device.HasCapability(CapabilityType.Pressure) ||
                                modelLower.Contains("glp", StringComparison.Ordinal) ||
                                modelLower.Contains("sensor", StringComparison.Ordinal);

        if (isReadOnlySensor)
        {
            var sensorTraits = new List<SmartHomeTrait>();
            if (device.HasCapability(CapabilityType.Temperature) ||
                modelLower.Contains("glp", StringComparison.Ordinal) ||
                (latestMetrics?.ContainsKey("temperature") == true))
            {
                sensorTraits.Add(SmartHomeTrait.TemperatureSensor);
            }

            if (device.HasCapability(CapabilityType.LevelTelemetry) ||
                modelLower.Contains("glp", StringComparison.Ordinal) ||
                (latestMetrics is not null && (latestMetrics.ContainsKey("gas_level") || latestMetrics.ContainsKey("level_percent"))))
            {
                sensorTraits.Add(SmartHomeTrait.LevelSensor);
            }

            if (sensorTraits.Count == 0)
            {
                sensorTraits.Add(SmartHomeTrait.TemperatureSensor);
            }

            return new[]
            {
                new SmartHomeEndpointDescriptor(
                    EndpointId: BuildEndpointId(device.Id, null),
                    DeviceId: device.Id,
                    Channel: null,
                    DisplayName: device.Name,
                    RoomHint: projectedAttrs.Room,
                    Manufacturer: manufacturer,
                    Model: modelName,
                    FirmwareVersion: projectedAttrs.FirmwareVersion,
                    ApplianceKind: SmartHomeApplianceKind.Sensor,
                    Traits: sensorTraits)
            };
        }

        return Array.Empty<SmartHomeEndpointDescriptor>();
    }

    public static SmartHomeEndpointState BuildEndpointState(
        string endpointId,
        Device device,
        int? channel,
        bool isOnline,
        IReadOnlyDictionary<string, double>? metrics)
    {
        int effectiveChannel = channel ?? 1;
        bool? isOn = ResolveChannelSwitchState(device.ChipId, effectiveChannel, metrics);

        double? tempCelsius = null;
        if (metrics is not null &&
            (metrics.TryGetValue("temperature", out double t) ||
             metrics.TryGetValue("temp_c", out t)))
        {
            tempCelsius = Math.Round(t, 1);
        }

        double? levelPct = null;
        if (metrics is not null &&
            (metrics.TryGetValue("gas_level", out double lvl) ||
             metrics.TryGetValue("level_percent", out lvl) ||
             metrics.TryGetValue("tank_level_pct", out lvl)))
        {
            levelPct = Math.Clamp(Math.Round(lvl, 1), 0d, 100d);
        }

        double? powerWatts = null;
        if (metrics is not null &&
            (metrics.TryGetValue("power", out double pw) ||
             metrics.TryGetValue("active_power", out pw) ||
             metrics.TryGetValue("powerWatts", out pw)))
        {
            powerWatts = Math.Round(pw, 1);
        }

        return new SmartHomeEndpointState(
            EndpointId: endpointId,
            DeviceId: device.Id,
            Channel: channel,
            IsOnline: isOnline,
            IsOn: isOn,
            TemperatureCelsius: tempCelsius,
            LevelPercent: levelPct,
            PowerWatts: powerWatts,
            LastUpdatedUtc: device.LastCommunicationAt ?? device.LastTelemetryAt ?? device.UpdatedAt);
    }

    public static bool? ResolveChannelSwitchState(
        string chipId,
        int channel,
        IReadOnlyDictionary<string, double>? metrics)
    {
        if (metrics is null || metrics.Count == 0)
        {
            return false;
        }

        string[] candidateKeys = channel == 1
            ? new[]
            {
                "switch_1",
                "relay_state_1",
                "relay_state",
                "switch_state",
                "relay_1_state_binary",
                "device_switch1_state_binary",
                $"{chipId}-01_state_binary"
            }
            : new[]
            {
                $"switch_{channel}",
                $"relay_state_{channel}",
                $"relay_{channel}_state_binary",
                $"device_switch{channel}_state_binary",
                $"{chipId}-{channel:D2}_state_binary"
            };

        foreach (var key in candidateKeys)
        {
            if (metrics.TryGetValue(key, out double val))
            {
                return val >= 0.5;
            }
        }

        return false;
    }

    public static SmartHomeApplianceKind MapDisplayAsToApplianceKind(string? displayAs)
    {
        if (!DeviceDisplayAsCatalog.TryNormalize(displayAs, out string normalized))
        {
            return SmartHomeApplianceKind.Switch;
        }

        return normalized switch
        {
            "light" => SmartHomeApplianceKind.Light,
            "outlet" or "refrigerator" or "rice_cooker" or "computer" => SmartHomeApplianceKind.Outlet,
            "fan" => SmartHomeApplianceKind.Fan,
            "heater" => SmartHomeApplianceKind.Heater,
            "air_conditioner" => SmartHomeApplianceKind.AirConditioner,
            "curtain" => SmartHomeApplianceKind.Curtain,
            "television" => SmartHomeApplianceKind.Television,
            _ => SmartHomeApplianceKind.Switch
        };
    }

    private static bool IsSmartHomeDisabledByAttribute(IReadOnlyList<DeviceAttribute>? attributes)
    {
        if (attributes is null) return false;
        var attr = attributes.FirstOrDefault(a =>
            a.Scope == AttributeScope.Shared &&
            string.Equals(a.Key, "smart_home_enabled", StringComparison.OrdinalIgnoreCase));
        if (attr is null) return false;
        string clean = DeviceAttributeProjection.UnquoteIfJsonString(attr.Value);
        return clean.Equals("false", StringComparison.OrdinalIgnoreCase) || clean == "0";
    }

    private static Dictionary<int, string> ParseChannelLabels(IReadOnlyList<DeviceAttribute>? attributes)
    {
        var result = new Dictionary<int, string>();
        if (attributes is null) return result;

        var attr = attributes.FirstOrDefault(a =>
            a.Scope == AttributeScope.Shared &&
            string.Equals(a.Key, "channel_labels_json", StringComparison.OrdinalIgnoreCase));
        if (attr is null || string.IsNullOrWhiteSpace(attr.Value)) return result;

        try
        {
            using var doc = JsonDocument.Parse(attr.Value);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (int.TryParse(prop.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ch) &&
                        ch is >= 1 and <= 16 &&
                        prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var label = prop.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(label))
                        {
                            result[ch] = label!;
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed channel label attribute
        }

        return result;
    }
}

public sealed class SmartHomePlatformService : ISmartHomePlatformService
{
    private readonly IDeviceRepository _deviceRepository;
    private readonly IDeviceAttributeRepository? _attributeRepository;
    private readonly IStateCacheService _stateCache;
    private readonly ITelemetryStore? _telemetryStore;
    private readonly IMqttClientMap? _mqttClientMap;
    private readonly ISender _sender;
    private readonly ISmartHomeStateReporter? _stateReporter;
    private readonly ILogger<SmartHomePlatformService> _logger;

    public SmartHomePlatformService(
        IDeviceRepository deviceRepository,
        IStateCacheService stateCache,
        ISender sender,
        ILogger<SmartHomePlatformService> logger,
        IDeviceAttributeRepository? attributeRepository = null,
        ITelemetryStore? telemetryStore = null,
        IMqttClientMap? mqttClientMap = null,
        ISmartHomeStateReporter? stateReporter = null)
    {
        _deviceRepository = deviceRepository;
        _stateCache = stateCache;
        _sender = sender;
        _logger = logger;
        _attributeRepository = attributeRepository;
        _telemetryStore = telemetryStore;
        _mqttClientMap = mqttClientMap;
        _stateReporter = stateReporter;
    }

    public async Task<IReadOnlyList<SmartHomeEndpointDescriptor>> DiscoverEndpointsAsync(
        Guid tenantId,
        CancellationToken cancellationToken = default)
    {
        var devices = await _deviceRepository.GetByTenantAsync(tenantId, null, cancellationToken);
        if (devices.Count == 0)
        {
            return Array.Empty<SmartHomeEndpointDescriptor>();
        }

        var metricsByDevice = await LoadMetricsWithShadowFallbackAsync(
            tenantId,
            devices.Select(d => d.Id).ToArray(),
            cancellationToken);

        var endpoints = new List<SmartHomeEndpointDescriptor>();
        foreach (var device in devices)
        {
            var attrs = _attributeRepository is not null
                ? await _attributeRepository.ListByDeviceAsync(device.Id, cancellationToken)
                : null;
            metricsByDevice.TryGetValue(device.Id, out var metrics);

            endpoints.AddRange(SmartHomeEndpointMapper.ProjectDeviceEndpoints(device, attrs, metrics));
        }

        return endpoints;
    }

    public async Task<IReadOnlyDictionary<string, SmartHomeEndpointState>> QueryStatesAsync(
        Guid tenantId,
        IReadOnlyList<string> endpointIds,
        CancellationToken cancellationToken = default)
    {
        var parsedTargets = new List<(string EndpointId, Guid DeviceId, int? Channel)>();
        var distinctDeviceIds = new HashSet<Guid>();

        foreach (var rawId in endpointIds)
        {
            if (SmartHomeEndpointMapper.TryParseEndpointId(rawId, out var devId, out var ch))
            {
                parsedTargets.Add((rawId.Trim(), devId, ch));
                distinctDeviceIds.Add(devId);
            }
        }

        var result = new Dictionary<string, SmartHomeEndpointState>(StringComparer.OrdinalIgnoreCase);
        if (parsedTargets.Count == 0)
        {
            return result;
        }

        var deviceMap = new Dictionary<Guid, Device>();
        foreach (var devId in distinctDeviceIds)
        {
            var dev = await _deviceRepository.GetByIdAsync(devId, cancellationToken);
            if (dev is not null && dev.TenantId == tenantId && dev.AdminStatus == DeviceAdminStatus.Active)
            {
                deviceMap[devId] = dev;
            }
        }

        var metricsByDevice = await LoadMetricsWithShadowFallbackAsync(
            tenantId,
            deviceMap.Keys.ToArray(),
            cancellationToken);

        var onlineByDevice = new Dictionary<Guid, bool>();
        foreach (var dev in deviceMap.Values)
        {
            onlineByDevice[dev.Id] = await ResolveEffectiveOnlineStatusAsync(dev, cancellationToken);
        }

        foreach (var (endpointId, devId, channel) in parsedTargets)
        {
            if (!deviceMap.TryGetValue(devId, out var dev))
            {
                continue;
            }

            metricsByDevice.TryGetValue(devId, out var metrics);
            bool isOnline = onlineByDevice.TryGetValue(devId, out bool onl) && onl;
            result[endpointId] = SmartHomeEndpointMapper.BuildEndpointState(endpointId, dev, channel, isOnline, metrics);
        }

        return result;
    }

    public async Task<IReadOnlyList<SmartHomeCommandOutcome>> ExecuteCommandsAsync(
        Guid tenantId,
        string requestedBy,
        IReadOnlyList<SmartHomeCommandRequest> commands,
        CancellationToken cancellationToken = default)
    {
        var outcomes = new List<SmartHomeCommandOutcome>(commands.Count);

        foreach (var cmd in commands)
        {
            if (!SmartHomeEndpointMapper.TryParseEndpointId(cmd.EndpointId, out var deviceId, out var channel))
            {
                outcomes.Add(new SmartHomeCommandOutcome(
                    cmd.EndpointId,
                    SmartHomeCommandOutcomeStatus.DeviceNotFound,
                    ErrorCode: "deviceNotFound"));
                continue;
            }

            var device = await _deviceRepository.GetByIdAsync(deviceId, cancellationToken);
            if (device is null || device.TenantId != tenantId || device.AdminStatus != DeviceAdminStatus.Active)
            {
                outcomes.Add(new SmartHomeCommandOutcome(
                    cmd.EndpointId,
                    SmartHomeCommandOutcomeStatus.DeviceNotFound,
                    ErrorCode: "deviceNotFound"));
                continue;
            }

            var attrs = _attributeRepository is not null
                ? await _attributeRepository.ListByDeviceAsync(device.Id, cancellationToken)
                : null;
            var projectedEndpoints = SmartHomeEndpointMapper.ProjectDeviceEndpoints(device, attrs, null);
            var matchedDescriptor = projectedEndpoints.FirstOrDefault(e =>
                string.Equals(e.EndpointId, cmd.EndpointId.Trim(), StringComparison.OrdinalIgnoreCase) ||
                (e.Channel is null && channel is null && e.DeviceId == device.Id));

            if (matchedDescriptor is null || !matchedDescriptor.Traits.Contains(SmartHomeTrait.OnOff))
            {
                outcomes.Add(new SmartHomeCommandOutcome(
                    cmd.EndpointId,
                    SmartHomeCommandOutcomeStatus.NotSupported,
                    ErrorCode: "functionNotSupported"));
                continue;
            }

            if (!string.Equals(cmd.Command, "OnOff", StringComparison.OrdinalIgnoreCase) || !cmd.TargetOnState.HasValue)
            {
                outcomes.Add(new SmartHomeCommandOutcome(
                    cmd.EndpointId,
                    SmartHomeCommandOutcomeStatus.NotSupported,
                    ErrorCode: "functionNotSupported"));
                continue;
            }

            int targetChannel = channel ?? 1;
            bool desiredOn = cmd.TargetOnState.Value;
            string payloadJson = JsonSerializer.Serialize(new
            {
                channel = targetChannel,
                state = desiredOn ? "on" : "off"
            });

            string? clientRequestId = string.IsNullOrWhiteSpace(cmd.RequestId)
                ? null
                : $"sh:{cmd.RequestId.Trim()}:{cmd.EndpointId.Trim()}";
            if (clientRequestId is { Length: > 95 })
            {
                clientRequestId = clientRequestId[..95];
            }

            // Crítico para domótica por voz: AllowOfflineQueueing = false para no encolar encendidos diferidos
            var dispatchResult = await _sender.Send(new SendCommandToDeviceCommand(
                TenantId: tenantId,
                DeviceId: device.Id,
                CommandName: "SET_POWER",
                PayloadJson: payloadJson,
                RequestedBy: requestedBy,
                ClientRequestId: clientRequestId,
                AllowOfflineQueueing: false), cancellationToken);

            if (dispatchResult.IsFailure)
            {
                bool isOffline = dispatchResult.Error.Code is "Device.Offline" or "Device.InErrorState";
                outcomes.Add(new SmartHomeCommandOutcome(
                    cmd.EndpointId,
                    isOffline ? SmartHomeCommandOutcomeStatus.DeviceOffline : SmartHomeCommandOutcomeStatus.NotSupported,
                    ErrorCode: isOffline ? "deviceOffline" : dispatchResult.Error.Code));
                continue;
            }

            var optimisticPatch = new Dictionary<string, double>
            {
                [$"switch_{targetChannel}"] = desiredOn ? 1d : 0d
            };
            if (targetChannel == 1)
            {
                optimisticPatch["relay_state"] = desiredOn ? 1d : 0d;
            }

            var shadowDelta = await _stateCache.UpdateDeviceMetricsShadowAsync(
                tenantId,
                device.Id,
                optimisticPatch,
                DateTime.UtcNow,
                cancellationToken);

            if (_stateReporter is not null && shadowDelta.Count > 0)
            {
                try
                {
                    await _stateReporter.ReportStateDeltaAsync(
                        tenantId,
                        device.Id,
                        shadowDelta,
                        isOnline: true,
                        causeType: "VOICE_INTERACTION",
                        cancellationToken: cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Best-effort SmartHome voice delta report failed for device {DeviceId}", device.Id);
                }
            }

            var updatedMetrics = await _stateCache.GetDeviceMetricsShadowAsync(tenantId, device.Id, cancellationToken)
                ?? optimisticPatch;
            var updatedState = SmartHomeEndpointMapper.BuildEndpointState(
                cmd.EndpointId.Trim(),
                device,
                channel,
                isOnline: true,
                metrics: updatedMetrics);

            outcomes.Add(new SmartHomeCommandOutcome(
                cmd.EndpointId.Trim(),
                SmartHomeCommandOutcomeStatus.Success,
                UpdatedState: updatedState));
        }

        return outcomes;
    }

    private async Task<Dictionary<Guid, IReadOnlyDictionary<string, double>>> LoadMetricsWithShadowFallbackAsync(
        Guid tenantId,
        Guid[] deviceIds,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, IReadOnlyDictionary<string, double>>();
        if (deviceIds.Length == 0)
        {
            return result;
        }

        var missingFromRedis = new List<Guid>();
        foreach (var devId in deviceIds)
        {
            var shadow = await _stateCache.GetDeviceMetricsShadowAsync(tenantId, devId, cancellationToken);
            if (shadow is not null && shadow.Count > 0)
            {
                result[devId] = shadow;
            }
            else
            {
                missingFromRedis.Add(devId);
            }
        }

        if (missingFromRedis.Count > 0 && _telemetryStore is not null)
        {
            var fromDb = await _telemetryStore.GetLatestMetricsByDevicesAsync(
                tenantId,
                missingFromRedis.ToArray(),
                cancellationToken);

            if (fromDb is not null)
            {
                foreach (var (devId, dbMetrics) in fromDb)
                {
                    result[devId] = dbMetrics;
                }
            }
        }

        return result;
    }

    private async Task<bool> ResolveEffectiveOnlineStatusAsync(Device device, CancellationToken cancellationToken)
    {
        if (device.OperationalStatus == DeviceOperationalStatus.Online)
        {
            return true;
        }

        if (_mqttClientMap is not null)
        {
            var activeClientId = await _mqttClientMap.GetClientIdAsync(device.ChipId, cancellationToken);
            if (!string.IsNullOrWhiteSpace(activeClientId))
            {
                return true;
            }
        }

        return false;
    }
}
