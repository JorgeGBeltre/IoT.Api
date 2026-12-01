using IoT.Application.Common.Interfaces;
using IoT.Application.Devices.Dtos;
using IoT.Application.Devices.Queries;
using IoT.Domain.Common;
using IoT.Domain.Entities;
using IoT.Domain.Enums;
using IoT.Domain.Repositories;
using MediatR;

namespace IoT.Application.Devices.Commands;

/// <summary>
/// Aprovisionamiento multi-modo en UN solo paso (BLE GATT Schema A/B, Compatible SoftAP HTTP,
/// Red Local LAN :8081 /zeroconf/*, Cable USB Web Serial AT+ y Reclamación por BindToken):
/// registra —o reutiliza— un dispositivo por su ChipId dentro del tenant del usuario autenticado,
/// lo deja asignado a un nodo <see cref="Customer"/>, acuña su ApiKey MQTT por-dispositivo,
/// persiste los atributos iniciales (<c>device_key</c>, <c>bind_token</c> y configuración
/// compartida del equipo) y devuelve el PAQUETE de conexión y las tramas listas para cada
/// transporte de adopción.
/// </summary>
public sealed record ProvisionDeviceCommand(
    Guid TenantId,
    string ChipId,
    string? MacAddress,
    string? Name,
    string? Model,
    string? Manufacturer,
    IReadOnlyList<CapabilityType>? Capabilities,
    string? IssuedBy,
    string? FirmwareVersion = null,
    string? PairingMode = null,
    string? DeviceKey = null,
    string? BindToken = null,
    string? WifiSsid = null,
    string? WifiPassword = null,
    IReadOnlyDictionary<string, string?>? DeviceParameters = null) : IRequest<Result<DeviceProvisioningResultDto>>;

public sealed class ProvisionDeviceCommandHandler
    : IRequestHandler<ProvisionDeviceCommand, Result<DeviceProvisioningResultDto>>
{
    private readonly IDeviceRepository _deviceRepository;
    private readonly ICustomerRepository _customerRepository;
    private readonly IDeviceApiKeyService _apiKeyService;
    private readonly IMqttConnectionInfoProvider _connectionInfo;
    private readonly ITenantContext _tenantContext;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IMqttSessionRevoker? _sessionRevoker;
    private readonly IDeviceAttributeRepository? _attributeRepository;
    private readonly ISharedAttributePushDispatcher? _pushDispatcher;
    private readonly IUnlinkedDeviceRegistry? _unlinkedDeviceRegistry;
    private readonly ITcpCommandGateway? _tcpCommandGateway;

    public ProvisionDeviceCommandHandler(
        IDeviceRepository deviceRepository,
        ICustomerRepository customerRepository,
        IDeviceApiKeyService apiKeyService,
        IMqttConnectionInfoProvider connectionInfo,
        ITenantContext tenantContext,
        IUnitOfWork unitOfWork,
        IMqttSessionRevoker? sessionRevoker = null,
        IDeviceAttributeRepository? attributeRepository = null,
        ISharedAttributePushDispatcher? pushDispatcher = null,
        IUnlinkedDeviceRegistry? unlinkedDeviceRegistry = null,
        ITcpCommandGateway? tcpCommandGateway = null)
    {
        _deviceRepository = deviceRepository;
        _customerRepository = customerRepository;
        _apiKeyService = apiKeyService;
        _connectionInfo = connectionInfo;
        _tenantContext = tenantContext;
        _unitOfWork = unitOfWork;
        _sessionRevoker = sessionRevoker;
        _attributeRepository = attributeRepository;
        _pushDispatcher = pushDispatcher;
        _unlinkedDeviceRegistry = unlinkedDeviceRegistry;
        _tcpCommandGateway = tcpCommandGateway;
    }

    public async Task<Result<DeviceProvisioningResultDto>> Handle(ProvisionDeviceCommand request, CancellationToken cancellationToken)
    {
        var chipId = NormalizeChipIdentifier(request.ChipId);
        if (string.IsNullOrWhiteSpace(chipId))
        {
            return Result<DeviceProvisioningResultDto>.Failure(
                new Error("Device.InvalidChipId", "ChipId is required."));
        }

        string resolvedPairingMode = string.IsNullOrWhiteSpace(request.PairingMode)
            ? "ble"
            : request.PairingMode.Trim().ToLowerInvariant();
        string? requestedOtaHmacKey = ExtractExplicitOtaHmacKey(request.DeviceParameters);

        // ¿Ya existe EN ESTE tenant? -> re-emparejamiento: se rota la ApiKey y se vuelve a
        // entregar el paquete. Cubre el equipo reseteado de fábrica que vuelve a parear y la
        // app que perdió la clave anterior (el texto plano sólo se muestra una vez).
        var existing = await _deviceRepository.GetByChipIdAsync(request.TenantId, chipId, cancellationToken);
        if (existing is not null)
        {
            string? existingDeviceKey = null;
            string? existingBindToken = null;
            string? existingOtaHmacKey = null;
            if (_attributeRepository is not null)
            {
                var existingServerAttrs = await _attributeRepository.GetByDeviceAndScopeAsync(
                    existing.Id, AttributeScope.Server, cancellationToken);
                existingDeviceKey = existingServerAttrs.FirstOrDefault(a => string.Equals(a.Key, "device_key", StringComparison.OrdinalIgnoreCase))?.Value;
                existingBindToken = existingServerAttrs.FirstOrDefault(a => string.Equals(a.Key, "bind_token", StringComparison.OrdinalIgnoreCase))?.Value;
                existingOtaHmacKey = existingServerAttrs.FirstOrDefault(a => string.Equals(a.Key, "ota_hmac_key", StringComparison.OrdinalIgnoreCase))?.Value;
            }

            string resolvedExistingDeviceKey = HasNonPlaceholderDeviceKey(request.DeviceKey)
                ? request.DeviceKey!.Trim()
                : (!string.IsNullOrWhiteSpace(existingDeviceKey) ? existingDeviceKey! : NormalizeDeviceKey(null));
            string resolvedExistingBindToken = !string.IsNullOrWhiteSpace(request.BindToken)
                ? request.BindToken.Trim()
                : (!string.IsNullOrWhiteSpace(existingBindToken) ? existingBindToken! : NormalizeBindToken(null));
            string resolvedExistingOtaHmacKey = !string.IsNullOrWhiteSpace(requestedOtaHmacKey)
                ? requestedOtaHmacKey!
                : (!string.IsNullOrWhiteSpace(existingOtaHmacKey) ? existingOtaHmacKey! : MintOtaHmacKeyHex());

            if (!string.IsNullOrWhiteSpace(request.Name))
            {
                var renameRes = existing.Rename(request.Name);
                if (renameRes.IsFailure)
                {
                    return Result<DeviceProvisioningResultDto>.Failure(renameRes.Error);
                }
            }

            existing.UpdateHardwareInfo(request.Model, request.Manufacturer);
            ApplyCapabilities(existing, request.Capabilities, request.Model ?? existing.Model, chipId, ExtractDeviceFamily(request.DeviceParameters));

            if (!string.IsNullOrWhiteSpace(request.FirmwareVersion))
            {
                existing.UpdateFirmwareVersion(request.FirmwareVersion);
            }

            var (rePlainKey, reError) = MintApiKey(existing, request.IssuedBy);
            if (reError is not null)
            {
                return Result<DeviceProvisioningResultDto>.Failure(reError);
            }

            _deviceRepository.Update(existing);
            await PersistProvisioningAttributesAsync(
                existing,
                resolvedExistingDeviceKey,
                resolvedExistingBindToken,
                resolvedExistingOtaHmacKey,
                resolvedPairingMode,
                request.DeviceParameters,
                cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            if (_unlinkedDeviceRegistry is not null)
            {
                await _unlinkedDeviceRegistry.ClearAsync(existing.ChipId, cancellationToken);
            }

            // Rotar la clave debe cerrar la sesión viva: si no, la credencial anterior seguiría
            // válida mientras el equipo no reconectara. Igual que RotateDeviceApiKeyCommand.
            if (_sessionRevoker is not null)
            {
                await _sessionRevoker.RevokeSessionAsync(
                    existing.ChipId, "la ApiKey MQTT del dispositivo se rotó al re-emparejar", cancellationToken);
            }

            _tcpCommandGateway?.DisconnectSession(existing.ChipId);

            await PushSharedAttributesBestEffortAsync(existing, request.DeviceParameters, cancellationToken);

            var reCreds = DeviceCredentialsMapper.ToDto(existing, _connectionInfo, rePlainKey);
            var reBundles = DeviceProvisioningBundleBuilder.Build(
                reCreds,
                resolvedExistingDeviceKey,
                resolvedExistingBindToken,
                request.WifiSsid,
                request.WifiPassword,
                request.DeviceParameters,
                resolvedExistingOtaHmacKey);

            return Result<DeviceProvisioningResultDto>.Success(new DeviceProvisioningResultDto(
                Created: false,
                Credentials: reCreds,
                DeviceKey: resolvedExistingDeviceKey,
                BindToken: resolvedExistingBindToken,
                PairingMode: resolvedPairingMode,
                Bundles: reBundles));
        }

        string resolvedDeviceKey = NormalizeDeviceKey(request.DeviceKey);
        string resolvedBindToken = NormalizeBindToken(request.BindToken);
        string resolvedOtaHmacKey = !string.IsNullOrWhiteSpace(requestedOtaHmacKey)
            ? requestedOtaHmacKey!
            : MintOtaHmacKeyHex();

        // Unicidad GLOBAL del ChipId/IMEI: un equipo físico vive en un solo tenant. Mismo
        // chequeo y mismo error no-filtrante que CreateDeviceCommand (impide reclamar el equipo
        // de otro tenant y evita un oráculo de existencia cross-tenant).
        if (await _deviceRepository.ExistsByChipIdGlobalAsync(chipId, cancellationToken))
        {
            return Result<DeviceProvisioningResultDto>.Failure(
                new Error("Device.ChipIdTaken", $"ChipId '{chipId}' ya está registrado en la plataforma."));
        }

        // El alta por BLE/SoftAP/LAN/Serial puede descubrir sólo el ChipId; MacAddress y Name son
        // obligatorios en Device.Create, así que se completan con valores derivados del ChipId
        // cuando la app no los manda (Model/Manufacturer ya tienen defaults en el dominio).
        var createResult = Device.Create(
            request.TenantId,
            chipId,
            string.IsNullOrWhiteSpace(request.MacAddress) ? chipId : request.MacAddress!,
            string.IsNullOrWhiteSpace(request.Name) ? $"Dispositivo {chipId}" : request.Name!,
            request.Model ?? string.Empty,
            request.Manufacturer ?? string.Empty,
            request.FirmwareVersion);
        if (createResult.IsFailure)
        {
            return Result<DeviceProvisioningResultDto>.Failure(createResult.Error);
        }

        var device = createResult.Value;

        // Mismo binding a Customer que el alta normal (ADR-013 E8.4a): nodo de la sesión si está
        // acotada; si no, el Customer RAÍZ del tenant. Nunca queda CustomerId nulo (NOT NULL + RLS).
        var customerId = _tenantContext.CustomerId
            ?? await _customerRepository.GetRootCustomerIdAsync(request.TenantId, cancellationToken);
        if (customerId is null || customerId.Value == Guid.Empty)
        {
            return Result<DeviceProvisioningResultDto>.Failure(new Error(
                "Device.NoCustomerNode",
                "El tenant no tiene un nodo Customer raíz al que asignar el dispositivo."));
        }
        device.AssignToCustomer(customerId.Value);

        ApplyCapabilities(device, request.Capabilities, request.Model ?? device.Model, chipId, ExtractDeviceFamily(request.DeviceParameters));

        var (plainKey, error) = MintApiKey(device, request.IssuedBy);
        if (error is not null)
        {
            return Result<DeviceProvisioningResultDto>.Failure(error);
        }

        await _deviceRepository.AddAsync(device, cancellationToken);
        await PersistProvisioningAttributesAsync(
            device,
            resolvedDeviceKey,
            resolvedBindToken,
            resolvedOtaHmacKey,
            resolvedPairingMode,
            request.DeviceParameters,
            cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        if (_unlinkedDeviceRegistry is not null)
        {
            await _unlinkedDeviceRegistry.ClearAsync(device.ChipId, cancellationToken);
        }

        await PushSharedAttributesBestEffortAsync(device, request.DeviceParameters, cancellationToken);

        var creds = DeviceCredentialsMapper.ToDto(device, _connectionInfo, plainKey);
        var bundles = DeviceProvisioningBundleBuilder.Build(
            creds,
            resolvedDeviceKey,
            resolvedBindToken,
            request.WifiSsid,
            request.WifiPassword,
            request.DeviceParameters,
            resolvedOtaHmacKey);

        return Result<DeviceProvisioningResultDto>.Success(new DeviceProvisioningResultDto(
            Created: true,
            Credentials: creds,
            DeviceKey: resolvedDeviceKey,
            BindToken: resolvedBindToken,
            PairingMode: resolvedPairingMode,
            Bundles: bundles));
    }

    private async Task PersistProvisioningAttributesAsync(
        Device device,
        string deviceKey,
        string bindToken,
        string otaHmacKey,
        string pairingMode,
        IReadOnlyDictionary<string, string?>? deviceParameters,
        CancellationToken cancellationToken)
    {
        if (_attributeRepository is null)
            return;

        await _attributeRepository.UpsertAsync(
            device.TenantId, device.Id, AttributeScope.Server, "device_key", deviceKey, cancellationToken);
        await _attributeRepository.UpsertAsync(
            device.TenantId, device.Id, AttributeScope.Server, "bind_token", bindToken, cancellationToken);
        await _attributeRepository.UpsertAsync(
            device.TenantId, device.Id, AttributeScope.Server, "ota_hmac_key", otaHmacKey, cancellationToken);
        await _attributeRepository.UpsertAsync(
            device.TenantId, device.Id, AttributeScope.Server, "pairing_mode", pairingMode, cancellationToken);

        if (deviceParameters is null)
            return;

        foreach (var (key, value) in deviceParameters)
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
                continue;

            string trimmedKey = key.Trim();
            if (string.Equals(trimmedKey, "ota_hmac_key", StringComparison.OrdinalIgnoreCase) ||
                SetDeviceAttributesCommandHandler.IsReservedServerKey(trimmedKey))
            {
                continue;
            }

            if (IsSensitiveParameterKey(trimmedKey))
            {
                continue;
            }

            await _attributeRepository.UpsertAsync(
                device.TenantId, device.Id, AttributeScope.Shared, trimmedKey, value.Trim(), cancellationToken);
        }
    }

    private async Task PushSharedAttributesBestEffortAsync(
        Device device,
        IReadOnlyDictionary<string, string?>? deviceParameters,
        CancellationToken cancellationToken)
    {
        if (_pushDispatcher is null || deviceParameters is null || deviceParameters.Count == 0)
            return;

        var sharedOnly = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in deviceParameters)
        {
            if (string.IsNullOrWhiteSpace(k) || string.IsNullOrWhiteSpace(v))
                continue;
            if (string.Equals(k, "ota_hmac_key", StringComparison.OrdinalIgnoreCase) ||
                SetDeviceAttributesCommandHandler.IsReservedServerKey(k.Trim()) ||
                IsSensitiveParameterKey(k.Trim()))
            {
                continue;
            }
            sharedOnly[k.Trim()] = v.Trim();
        }

        if (sharedOnly.Count == 0)
            return;

        try
        {
            await _pushDispatcher.PushSharedAttributesAsync(device, sharedOnly, cancellationToken);
        }
        catch
        {
            // Despacho best-effort: el equipo puede estar aún en proceso de reinicio tras el emparejamiento.
        }
    }

    internal static string NormalizeChipIdentifier(string? rawChipId)
    {
        if (string.IsNullOrWhiteSpace(rawChipId))
        {
            return string.Empty;
        }

        var trimmed = rawChipId.Trim();
        // Si llega con separadores de MAC (p.ej. 2C:BC:BB:05:1B:B8), canonizar a HEX limpio.
        if (trimmed.Length == 17 && (trimmed.Contains(':') || trimmed.Contains('-')))
        {
            var compact = trimmed.Replace(":", string.Empty).Replace("-", string.Empty);
            if (compact.Length == 12 && compact.All(Uri.IsHexDigit))
            {
                return compact.ToUpperInvariant();
            }
        }

        return trimmed;
    }

    internal static string MintOtaHmacKeyHex() =>
        Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    private static string? ExtractExplicitOtaHmacKey(IReadOnlyDictionary<string, string?>? parameters)
    {
        if (parameters is null) return null;
        foreach (var (k, v) in parameters)
        {
            if (string.Equals(k?.Trim(), "ota_hmac_key", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(v))
            {
                return v.Trim();
            }
        }
        return null;
    }

    private static bool HasNonPlaceholderDeviceKey(string? rawDeviceKey) =>
        !string.IsNullOrWhiteSpace(rawDeviceKey) &&
        !string.Equals(rawDeviceKey.Trim(), "00000000-0000-0000-0000-000000000000", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSensitiveParameterKey(string key) =>
        string.Equals(key, "password", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "pass", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "wifi_pass", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "wifi_password", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "wifipass", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "wifipassword", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "apn_pass", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "apn_password", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "apnpass", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "apnpassword", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractDeviceFamily(IReadOnlyDictionary<string, string?>? parameters)
    {
        if (parameters is null) return null;
        if (parameters.TryGetValue("device_family", out var df) && !string.IsNullOrWhiteSpace(df))
            return df.Trim();
        if (parameters.TryGetValue("deviceFamily", out var dfCamel) && !string.IsNullOrWhiteSpace(dfCamel))
            return dfCamel.Trim();
        return null;
    }

    private static string NormalizeDeviceKey(string? rawDeviceKey)
    {
        if (!string.IsNullOrWhiteSpace(rawDeviceKey) &&
            !string.Equals(rawDeviceKey.Trim(), "00000000-0000-0000-0000-000000000000", StringComparison.OrdinalIgnoreCase))
        {
            return rawDeviceKey.Trim();
        }
        return Guid.NewGuid().ToString("D");
    }

    private static string NormalizeBindToken(string? rawBindToken)
    {
        if (!string.IsNullOrWhiteSpace(rawBindToken))
        {
            return rawBindToken.Trim();
        }
        return $"bt_{Guid.NewGuid():N}"[..19];
    }

    internal static void ApplyCapabilities(
        Device device,
        IReadOnlyList<CapabilityType>? capabilities,
        string? model,
        string? chipId = null,
        string? deviceFamily = null)
    {
        IReadOnlyList<CapabilityType> resolved = capabilities is { Count: > 0 }
            ? capabilities
            : InferCapabilitiesFromMetadata(model, chipId, deviceFamily);

        if (resolved.Count == 0)
        {
            return;
        }

        foreach (var capability in resolved)
        {
            device.AssignCapability(capability);
        }

        // Si se re-aprovisiona un interruptor previamente clasificado por error como GPS (o viceversa),
        // se limpia la capacidad contradictoria que no forma parte del conjunto resuelto.
        if (resolved.Contains(CapabilityType.Switch) &&
            !resolved.Contains(CapabilityType.Gps) &&
            device.HasCapability(CapabilityType.Gps))
        {
            device.RemoveCapability(CapabilityType.Gps);
        }
        else if (!resolved.Contains(CapabilityType.Switch) &&
                 device.HasCapability(CapabilityType.Switch))
        {
            device.RemoveCapability(CapabilityType.Switch);
        }
    }

    public static IReadOnlyList<CapabilityType> InferCapabilitiesFromMetadata(
        string? model,
        string? chipId = null,
        string? deviceFamily = null)
    {
        string m = (model ?? string.Empty).Trim().ToLowerInvariant();
        string c = (chipId ?? string.Empty).Trim().ToUpperInvariant();
        string f = (deviceFamily ?? string.Empty).Trim().ToLowerInvariant();

        if (f is "gps_esp32" ||
            m.Contains("gps_esp32", StringComparison.Ordinal) ||
            m.Contains("gps-esp32", StringComparison.Ordinal) ||
            m.Contains("gps-relay", StringComparison.Ordinal) ||
            (m.Contains("gps", StringComparison.Ordinal) && m.Contains("relay", StringComparison.Ordinal)))
        {
            return [CapabilityType.Gps, CapabilityType.Switch];
        }

        if (f is "fligo_iot" or "toour_iot" ||
            m.Contains("validator", StringComparison.Ordinal) ||
            m.Contains("fligo", StringComparison.Ordinal) ||
            m.Contains("toour", StringComparison.Ordinal) ||
            m.Contains("ticket", StringComparison.Ordinal) ||
            m.Contains("nfc", StringComparison.Ordinal) ||
            c.StartsWith("FLIGO-", StringComparison.Ordinal) ||
            c.StartsWith("TOOUR-", StringComparison.Ordinal))
        {
            return [CapabilityType.Gps, CapabilityType.NfcTicket, CapabilityType.QrReader];
        }

        if (f is "glp_pressure" ||
            m.Contains("glp", StringComparison.Ordinal) ||
            m.Contains("pressure", StringComparison.Ordinal) ||
            m.Contains("level", StringComparison.Ordinal) ||
            m.Contains("tank", StringComparison.Ordinal) ||
            c.StartsWith("GLP-", StringComparison.Ordinal))
        {
            return [CapabilityType.LevelTelemetry, CapabilityType.Pressure];
        }

        if (f is "gps_esp8266" ||
            m.Contains("gps", StringComparison.Ordinal) ||
            m.Contains("gv50", StringComparison.Ordinal) ||
            m.Contains("tracker", StringComparison.Ordinal) ||
            m.Contains("rastreador", StringComparison.Ordinal) ||
            m.Contains("teltonika", StringComparison.Ordinal) ||
            m.Contains("gt06", StringComparison.Ordinal) ||
            m.Contains("coban", StringComparison.Ordinal) ||
            m.Contains("mictrack", StringComparison.Ordinal) ||
            m.Contains("queclink", StringComparison.Ordinal) ||
            m.Contains("istartek", StringComparison.Ordinal) ||
            m.Contains("jointech", StringComparison.Ordinal) ||
            c.StartsWith("GPS-", StringComparison.Ordinal))
        {
            return [CapabilityType.Gps];
        }

        if (f is "relay_wifi" ||
            m.Contains("relay", StringComparison.Ordinal) ||
            m.Contains("switch", StringComparison.Ordinal) ||
            m.Contains("interruptor", StringComparison.Ordinal) ||
            m.Contains("psc-", StringComparison.Ordinal) ||
            m.Contains("vesis", StringComparison.Ordinal) ||
            m.Contains("plug", StringComparison.Ordinal) ||
            m.Contains("minir", StringComparison.Ordinal) ||
            c.StartsWith("RELAY-", StringComparison.Ordinal) ||
            c.StartsWith("SWITCH-", StringComparison.Ordinal) ||
            c.StartsWith("VESIS-", StringComparison.Ordinal))
        {
            return [CapabilityType.Switch];
        }

        return Array.Empty<CapabilityType>();
    }

    /// <summary>
    /// Genera una ApiKey por-dispositivo y fija su hash+huella en el equipo. Devuelve el texto
    /// plano (a inyectar como cuenta) o el error si el dominio rechaza la credencial.
    /// </summary>
    private (string PlainKey, Error? Error) MintApiKey(Device device, string? issuedBy)
    {
        var (plainKey, hash, fingerprint) = _apiKeyService.Generate();
        var setResult = device.SetMqttApiKey(hash, fingerprint, issuedBy);
        return setResult.IsFailure ? (string.Empty, setResult.Error) : (plainKey, null);
    }
}
