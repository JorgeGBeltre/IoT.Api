using System.Security.Cryptography;
using System.Text;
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
/// Reclamación / vinculación de dispositivo por clave de reclamación (<c>bind_token</c> o <c>device_key</c>),
/// inspirada en el flujo de Device Claiming de ThingsBoard.
/// <para>
/// Cubre la adopción desde PCs o laptops sin Bluetooth:
/// <list type="number">
///   <item><description>Cuando un equipo ya fue pre-aprovisionado o conectado por SmartConfig / Portal Cautivo con un <c>bind_token</c> o <c>device_key</c>, valida en tiempo constante que el secreto coincida, vincula el equipo al nodo <see cref="Customer"/> del operador, rota la ApiKey MQTT y devuelve el paquete completo.</description></item>
///   <item><description>Cuando el equipo aún no existe en el tenant (y no pertenece a otro tenant), lo da de alta vinculando el <c>claimSecret</c> como su <c>bind_token</c> oficial.</description></item>
/// </list>
/// </para>
/// </summary>
public sealed record ClaimDeviceCommand(
    Guid TenantId,
    string ChipId,
    string ClaimSecret,
    string? Name = null,
    string? Model = null,
    string? Manufacturer = null,
    string? MacAddress = null,
    Guid? TargetCustomerId = null,
    string? IssuedBy = null,
    bool AllowCustomerReassignment = true) : IRequest<Result<DeviceProvisioningResultDto>>;

public sealed class ClaimDeviceCommandHandler
    : IRequestHandler<ClaimDeviceCommand, Result<DeviceProvisioningResultDto>>
{
    private readonly IDeviceRepository _deviceRepository;
    private readonly ICustomerRepository _customerRepository;
    private readonly IDeviceAttributeRepository _attributeRepository;
    private readonly IDeviceApiKeyService _apiKeyService;
    private readonly IMqttConnectionInfoProvider _connectionInfo;
    private readonly ITenantContext _tenantContext;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IMqttSessionRevoker? _sessionRevoker;
    private readonly IUnlinkedDeviceRegistry? _unlinkedDeviceRegistry;
    private readonly ITcpCommandGateway? _tcpCommandGateway;

    public ClaimDeviceCommandHandler(
        IDeviceRepository deviceRepository,
        ICustomerRepository customerRepository,
        IDeviceAttributeRepository attributeRepository,
        IDeviceApiKeyService apiKeyService,
        IMqttConnectionInfoProvider connectionInfo,
        ITenantContext tenantContext,
        IUnitOfWork unitOfWork,
        IMqttSessionRevoker? sessionRevoker = null,
        IUnlinkedDeviceRegistry? unlinkedDeviceRegistry = null,
        ITcpCommandGateway? tcpCommandGateway = null)
    {
        _deviceRepository = deviceRepository;
        _customerRepository = customerRepository;
        _attributeRepository = attributeRepository;
        _apiKeyService = apiKeyService;
        _connectionInfo = connectionInfo;
        _tenantContext = tenantContext;
        _unitOfWork = unitOfWork;
        _sessionRevoker = sessionRevoker;
        _unlinkedDeviceRegistry = unlinkedDeviceRegistry;
        _tcpCommandGateway = tcpCommandGateway;
    }

    public async Task<Result<DeviceProvisioningResultDto>> Handle(
        ClaimDeviceCommand request,
        CancellationToken cancellationToken)
    {
        string chipId = ProvisionDeviceCommandHandler.NormalizeChipIdentifier(request.ChipId);
        if (string.IsNullOrWhiteSpace(chipId))
        {
            return Result<DeviceProvisioningResultDto>.Failure(
                new Error("Device.InvalidChipId", "El ChipId es obligatorio para reclamar el dispositivo."));
        }

        string claimSecret = request.ClaimSecret?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(claimSecret) || claimSecret.Length < 8)
        {
            return Result<DeviceProvisioningResultDto>.Failure(
                new Error("Device.InvalidClaimSecret", "El token de reclamación (bind_token / device_key) debe tener al menos 8 caracteres."));
        }

        // Reject deterministic legacy MAC XOR secrets (MAC ^ 0x5A5A5A5A5A5A)
        string? legacyDerivedKey = UnlinkDeviceCommandHandler.TryDeriveDefaultEsp32DeviceKey(chipId);
        if (!string.IsNullOrEmpty(legacyDerivedKey) && ConstantTimeEquals(claimSecret, legacyDerivedKey))
        {
            return Result<DeviceProvisioningResultDto>.Failure(
                new Error("Device.InvalidClaimSecret", "No se permiten claves derivadas determinísticamente del ChipId como secreto de reclamación."));
        }

        // Snapshot caller hierarchy BEFORE BeginSystemOperation() clears CustomerId / CustomerSubtreeIds!
        Guid? callerCustomerId = _tenantContext.CustomerId;
        string? callerCustomerPath = _tenantContext.CustomerPath;
        IReadOnlyCollection<Guid>? callerSubtreeIds = _tenantContext.CustomerSubtreeIds is null
            ? null
            : _tenantContext.CustomerSubtreeIds.ToArray();
        bool isSubCustomerCaller = !string.IsNullOrEmpty(callerCustomerPath) || callerSubtreeIds is not null;

        var existing = await _deviceRepository.GetByChipIdAsync(request.TenantId, chipId, cancellationToken);
        bool loadedCrossSubtreeFromRootPool = false;
        if (existing is null)
        {
            using (_tenantContext.BeginSystemOperation())
            {
                var globalExisting = await _deviceRepository.GetByChipIdGlobalAsync(chipId, cancellationToken);
                if (globalExisting is not null)
                {
                    if (globalExisting.TenantId != request.TenantId)
                    {
                        return Result<DeviceProvisioningResultDto>.Failure(
                            new Error("Device.ChipIdTaken", $"ChipId '{chipId}' ya está registrado en la plataforma."));
                    }

                    var rootCustomerId = await _customerRepository.GetRootCustomerIdAsync(request.TenantId, cancellationToken);
                    bool isAtTenantRoot = rootCustomerId.HasValue && globalExisting.CustomerId == rootCustomerId.Value;
                    bool isWithinCallerSubtree = !isSubCustomerCaller ||
                                                 (callerSubtreeIds is not null &&
                                                  globalExisting.CustomerId.HasValue &&
                                                  callerSubtreeIds.Contains(globalExisting.CustomerId.Value));

                    if (!isWithinCallerSubtree)
                    {
                        // Sub-customers may NEVER claim sibling/non-root ancestor devices, and may only claim a root-owned
                        // device when it is explicitly marked claimable/preprovisioned or unlinked.
                        if (!isAtTenantRoot)
                        {
                            return Result<DeviceProvisioningResultDto>.Failure(
                                new Error("Device.ChipIdTaken", $"ChipId '{chipId}' ya está registrado en la plataforma."));
                        }

                        var rootServerAttrs = await _attributeRepository.GetByDeviceAndScopeAsync(
                            globalExisting.Id, AttributeScope.Server, cancellationToken);
                        string? claimableFlag = rootServerAttrs.FirstOrDefault(a => string.Equals(a.Key, "claimable", StringComparison.OrdinalIgnoreCase))?.Value;
                        string? pairingModeAttr = rootServerAttrs.FirstOrDefault(a => string.Equals(a.Key, "pairing_mode", StringComparison.OrdinalIgnoreCase))?.Value;
                        bool isUnlinked = _unlinkedDeviceRegistry is not null &&
                                          await _unlinkedDeviceRegistry.GetAsync(chipId, cancellationToken) is not null;
                        bool explicitlyClaimableAtRoot =
                            string.Equals(claimableFlag, "true", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(pairingModeAttr, "preprovisioned", StringComparison.OrdinalIgnoreCase) ||
                            isUnlinked;

                        if (!explicitlyClaimableAtRoot)
                        {
                            return Result<DeviceProvisioningResultDto>.Failure(
                                new Error("Device.ChipIdTaken", $"ChipId '{chipId}' ya está registrado en la plataforma."));
                        }

                        loadedCrossSubtreeFromRootPool = true;
                    }

                    existing = globalExisting;
                }
            }
        }

        if (existing is not null)
        {
            IReadOnlyList<DeviceAttribute> serverAttrs;
            using (_tenantContext.BeginSystemOperation())
            {
                serverAttrs = await _attributeRepository.GetByDeviceAndScopeAsync(
                    existing.Id, AttributeScope.Server, cancellationToken);
            }

            string? storedBindToken = serverAttrs.FirstOrDefault(a => string.Equals(a.Key, "bind_token", StringComparison.OrdinalIgnoreCase))?.Value;
            string? storedDeviceKey = serverAttrs.FirstOrDefault(a => string.Equals(a.Key, "device_key", StringComparison.OrdinalIgnoreCase))?.Value;
            string? storedOtaHmacKey = serverAttrs.FirstOrDefault(a => string.Equals(a.Key, "ota_hmac_key", StringComparison.OrdinalIgnoreCase))?.Value;

            bool hasConfiguredSecret = !string.IsNullOrWhiteSpace(storedBindToken) || !string.IsNullOrWhiteSpace(storedDeviceKey);
            if (!hasConfiguredSecret)
            {
                return Result<DeviceProvisioningResultDto>.Failure(
                    new Error("Device.NotClaimable", "El dispositivo existente no tiene bind_token ni device_key de servidor configurado para reclamación."));
            }

            bool matchesBind = ConstantTimeEquals(claimSecret, storedBindToken);
            bool matchesKey = ConstantTimeEquals(claimSecret, storedDeviceKey);
            if (!matchesBind && !matchesKey)
            {
                return Result<DeviceProvisioningResultDto>.Failure(
                    new Error("Device.InvalidClaimSecret", "El token de reclamación no coincide con el bind_token o device_key registrado del dispositivo."));
            }

            Guid? targetCustomer = request.TargetCustomerId ?? callerCustomerId;
            if (targetCustomer.HasValue && targetCustomer.Value != Guid.Empty)
            {
                if (callerSubtreeIds is not null && !callerSubtreeIds.Contains(targetCustomer.Value))
                {
                    return Result<DeviceProvisioningResultDto>.Failure(
                        new Error("Customer.Forbidden", "El nodo Customer destino está fuera del subárbol autorizado del usuario."));
                }

                bool changesOwner = existing.CustomerId != targetCustomer.Value;
                if (changesOwner && !request.AllowCustomerReassignment && !loadedCrossSubtreeFromRootPool)
                {
                    return Result<DeviceProvisioningResultDto>.Failure(
                        new Error("Customer.Forbidden", "Se requiere rol de administrador de cliente (CustomerAdmin) para reasignar el nodo dueño de un dispositivo existente."));
                }

                existing.AssignToCustomer(targetCustomer.Value);
            }

            var (plainKey, keyErr) = MintApiKey(existing, request.IssuedBy);
            if (keyErr is not null)
            {
                return Result<DeviceProvisioningResultDto>.Failure(keyErr);
            }

            bool deviceKeyWasMintedNow = string.IsNullOrWhiteSpace(storedDeviceKey);
            string effectiveDeviceKey = !deviceKeyWasMintedNow
                ? storedDeviceKey!
                : Guid.NewGuid().ToString("D");
            // Always rotate bind_token upon successful claim so previous installer/owner tokens cannot re-claim!
            string rotatedBindToken = $"bt_{Guid.NewGuid():N}"[..19];
            string effectiveOtaHmacKey = !string.IsNullOrWhiteSpace(storedOtaHmacKey)
                ? storedOtaHmacKey!
                : ProvisionDeviceCommandHandler.MintOtaHmacKeyHex();

            using (_tenantContext.BeginSystemOperation())
            {
                _deviceRepository.Update(existing);
                await _attributeRepository.UpsertAsync(
                    existing.TenantId, existing.Id, AttributeScope.Server, "device_key", effectiveDeviceKey, cancellationToken);
                await _attributeRepository.UpsertAsync(
                    existing.TenantId, existing.Id, AttributeScope.Server, "bind_token", rotatedBindToken, cancellationToken);
                await _attributeRepository.UpsertAsync(
                    existing.TenantId, existing.Id, AttributeScope.Server, "ota_hmac_key", effectiveOtaHmacKey, cancellationToken);
                await _attributeRepository.UpsertAsync(
                    existing.TenantId, existing.Id, AttributeScope.Server, "claimable", "false", cancellationToken);
                await _attributeRepository.UpsertAsync(
                    existing.TenantId, existing.Id, AttributeScope.Server, "pairing_mode", "claim", cancellationToken);
                await _unitOfWork.SaveChangesAsync(cancellationToken);
            }

            if (_unlinkedDeviceRegistry is not null)
            {
                await _unlinkedDeviceRegistry.ClearAsync(existing.ChipId, cancellationToken);
            }

            if (_sessionRevoker is not null)
            {
                await _sessionRevoker.RevokeSessionAsync(
                    existing.ChipId, "la ApiKey MQTT se rotó al reclamar el dispositivo", cancellationToken);
            }

            _tcpCommandGateway?.DisconnectSession(existing.ChipId);

            var creds = DeviceCredentialsMapper.ToDto(existing, _connectionInfo, plainKey);
            var bundles = DeviceProvisioningBundleBuilder.Build(
                creds,
                effectiveDeviceKey,
                rotatedBindToken,
                otaHmacKey: effectiveOtaHmacKey);

            // Do not disclose pre-existing storedDeviceKey in plaintext if the caller only knew bind_token
            string? returnedDeviceKey = (deviceKeyWasMintedNow || matchesKey) ? effectiveDeviceKey : null;

            return Result<DeviceProvisioningResultDto>.Success(new DeviceProvisioningResultDto(
                Created: false,
                Credentials: creds,
                DeviceKey: returnedDeviceKey,
                BindToken: rotatedBindToken,
                PairingMode: "claim",
                Bundles: bundles));
        }

        if (await _deviceRepository.ExistsByChipIdGlobalAsync(chipId, cancellationToken))
        {
            return Result<DeviceProvisioningResultDto>.Failure(
                new Error("Device.ChipIdTaken", $"ChipId '{chipId}' ya está registrado en la plataforma."));
        }

        var createResult = Device.Create(
            request.TenantId,
            chipId,
            string.IsNullOrWhiteSpace(request.MacAddress) ? chipId : request.MacAddress!,
            string.IsNullOrWhiteSpace(request.Name) ? $"Dispositivo {chipId}" : request.Name!,
            request.Model ?? string.Empty,
            request.Manufacturer ?? string.Empty);

        if (createResult.IsFailure)
        {
            return Result<DeviceProvisioningResultDto>.Failure(createResult.Error);
        }

        var device = createResult.Value;
        var customerId = request.TargetCustomerId
            ?? callerCustomerId
            ?? await _customerRepository.GetRootCustomerIdAsync(request.TenantId, cancellationToken);

        if (customerId is null || customerId.Value == Guid.Empty)
        {
            return Result<DeviceProvisioningResultDto>.Failure(new Error(
                "Device.NoCustomerNode",
                "El tenant no tiene un nodo Customer raíz al que asignar el dispositivo."));
        }

        if (callerSubtreeIds is not null && !callerSubtreeIds.Contains(customerId.Value))
        {
            return Result<DeviceProvisioningResultDto>.Failure(new Error(
                "Customer.Forbidden",
                "El nodo Customer destino está fuera del subárbol autorizado del usuario."));
        }

        device.AssignToCustomer(customerId.Value);
        var inferredCaps = ProvisionDeviceCommandHandler.InferCapabilitiesFromMetadata(request.Model ?? device.Model, chipId);
        if (inferredCaps.Count > 0)
        {
            ProvisionDeviceCommandHandler.ApplyCapabilities(device, inferredCaps, request.Model ?? device.Model, chipId);
        }
        else
        {
            device.AssignCapability(CapabilityType.Switch);
        }

        var (newPlainKey, mintErr) = MintApiKey(device, request.IssuedBy);
        if (mintErr is not null)
        {
            return Result<DeviceProvisioningResultDto>.Failure(mintErr);
        }

        string newDeviceKey = claimSecret.Length == 36 ? claimSecret : Guid.NewGuid().ToString("D");
        string newRotatedBindToken = $"bt_{Guid.NewGuid():N}"[..19];
        string newOtaHmacKey = ProvisionDeviceCommandHandler.MintOtaHmacKeyHex();

        await _deviceRepository.AddAsync(device, cancellationToken);
        await _attributeRepository.UpsertAsync(
            device.TenantId, device.Id, AttributeScope.Server, "device_key", newDeviceKey, cancellationToken);
        await _attributeRepository.UpsertAsync(
            device.TenantId, device.Id, AttributeScope.Server, "bind_token", newRotatedBindToken, cancellationToken);
        await _attributeRepository.UpsertAsync(
            device.TenantId, device.Id, AttributeScope.Server, "ota_hmac_key", newOtaHmacKey, cancellationToken);
        await _attributeRepository.UpsertAsync(
            device.TenantId, device.Id, AttributeScope.Server, "pairing_mode", "claim", cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        if (_unlinkedDeviceRegistry is not null)
        {
            await _unlinkedDeviceRegistry.ClearAsync(device.ChipId, cancellationToken);
        }

        var newCreds = DeviceCredentialsMapper.ToDto(device, _connectionInfo, newPlainKey);
        var newBundles = DeviceProvisioningBundleBuilder.Build(
            newCreds,
            newDeviceKey,
            newRotatedBindToken,
            otaHmacKey: newOtaHmacKey);

        return Result<DeviceProvisioningResultDto>.Success(new DeviceProvisioningResultDto(
            Created: true,
            Credentials: newCreds,
            DeviceKey: newDeviceKey,
            BindToken: newRotatedBindToken,
            PairingMode: "claim",
            Bundles: newBundles));
    }

    private (string PlainKey, Error? Error) MintApiKey(Device device, string? issuedBy)
    {
        var (plainKey, hash, fingerprint) = _apiKeyService.Generate();
        var setResult = device.SetMqttApiKey(hash, fingerprint, issuedBy);
        return setResult.IsFailure ? (string.Empty, setResult.Error) : (plainKey, null);
    }

    private static bool ConstantTimeEquals(string? candidate, string? expected)
    {
        if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(expected))
            return false;

        byte[] a = Encoding.UTF8.GetBytes(candidate.Trim());
        byte[] b = Encoding.UTF8.GetBytes(expected.Trim());
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}

