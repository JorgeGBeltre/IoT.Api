using IoT.Domain.Common;
using IoT.Domain.Entities;

namespace IoT.Application.Common.Interfaces;

public enum SmartHomeApplianceKind
{
    Switch = 1,
    Light = 2,
    Outlet = 3,
    Fan = 4,
    Heater = 5,
    AirConditioner = 6,
    Curtain = 7,
    Television = 8,
    Sensor = 9
}

public enum SmartHomeTrait
{
    OnOff = 1,
    TemperatureSensor = 2,
    LevelSensor = 3,
    PowerSensor = 4
}

public sealed record SmartHomeEndpointDescriptor(
    string EndpointId,
    Guid DeviceId,
    int? Channel,
    string DisplayName,
    string? RoomHint,
    string Manufacturer,
    string Model,
    string? FirmwareVersion,
    SmartHomeApplianceKind ApplianceKind,
    IReadOnlyList<SmartHomeTrait> Traits);

public sealed record SmartHomeEndpointState(
    string EndpointId,
    Guid DeviceId,
    int? Channel,
    bool IsOnline,
    bool? IsOn,
    double? TemperatureCelsius,
    double? LevelPercent,
    double? PowerWatts,
    DateTime LastUpdatedUtc);

public sealed record SmartHomeCommandRequest(
    string EndpointId,
    string Command,
    bool? TargetOnState = null,
    string? RequestId = null);

public enum SmartHomeCommandOutcomeStatus
{
    Success = 1,
    Pending = 2,
    DeviceOffline = 3,
    DeviceNotFound = 4,
    NotSupported = 5,
    Unauthorized = 6
}

public sealed record SmartHomeCommandOutcome(
    string EndpointId,
    SmartHomeCommandOutcomeStatus Status,
    SmartHomeEndpointState? UpdatedState = null,
    string? ErrorCode = null);

public interface ISmartHomePlatformService
{
    Task<IReadOnlyList<SmartHomeEndpointDescriptor>> DiscoverEndpointsAsync(
        Guid tenantId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, SmartHomeEndpointState>> QueryStatesAsync(
        Guid tenantId,
        IReadOnlyList<string> endpointIds,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SmartHomeCommandOutcome>> ExecuteCommandsAsync(
        Guid tenantId,
        string requestedBy,
        IReadOnlyList<SmartHomeCommandRequest> commands,
        CancellationToken cancellationToken = default);
}

public sealed record SmartHomeValidatedClient(
    string ClientId,
    SmartHomeProvider Provider,
    string ProviderDisplayName,
    string RedirectUri);

public sealed record SmartHomeTokenExchangeRequest(
    string GrantType,
    string ClientId,
    string ClientSecret,
    string? Code = null,
    string? RedirectUri = null,
    string? RefreshToken = null,
    string? CodeVerifier = null);

public sealed record SmartHomeOAuthTokenResponse(
    string AccessToken,
    string TokenType,
    int ExpiresInSeconds,
    string RefreshToken);

public sealed record SmartHomeAuthenticatedPrincipal(
    Guid TenantId,
    Guid UserId,
    Guid CustomerId,
    string? CustomerPath,
    Guid AccountLinkId,
    SmartHomeProvider Provider,
    string ExternalAgentUserId,
    string Username);

public sealed record SmartHomeAccountLinkDto(
    Guid Id,
    string Provider,
    string ProviderDisplayName,
    string ExternalAgentUserId,
    bool IsActive,
    bool ProactiveReportingActive,
    DateTime LinkedAtUtc,
    DateTime? LastUsedAtUtc);

public interface ISmartHomeOAuthService
{
    Result<SmartHomeValidatedClient> ValidateAuthorizeRequest(
        string? clientId,
        string? redirectUri,
        string? responseType,
        string? state,
        string? codeChallenge = null,
        string? codeChallengeMethod = null);

    Task<Result<string>> ApproveAuthorizationAsync(
        Guid tenantId,
        Guid userId,
        Guid? customerId,
        string clientId,
        string redirectUri,
        string? scope,
        string? state,
        string? codeChallenge,
        string? codeChallengeMethod,
        CancellationToken cancellationToken = default);

    Task<Result<SmartHomeOAuthTokenResponse>> ExchangeTokenAsync(
        SmartHomeTokenExchangeRequest request,
        CancellationToken cancellationToken = default);

    Task<SmartHomeAuthenticatedPrincipal?> ValidateSmartHomeAccessTokenAsync(
        string? accessToken,
        CancellationToken cancellationToken = default);

    Task<Result> StoreAlexaProactiveGrantAsync(
        Guid accountLinkId,
        string grantCode,
        CancellationToken cancellationToken = default);

    Task<Result> StoreSmartThingsCallbackGrantAsync(
        Guid accountLinkId,
        string? callbackTokenUrl,
        string? stateCallbackUrl,
        string? grantCode,
        string? clientId,
        CancellationToken cancellationToken = default);

    Task<Result> DisconnectProviderAsync(
        Guid tenantId,
        Guid userId,
        SmartHomeProvider provider,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SmartHomeAccountLinkDto>> ListAccountLinksAsync(
        Guid tenantId,
        Guid userId,
        CancellationToken cancellationToken = default);

    Task<Result> RevokeAccountLinkAsync(
        Guid tenantId,
        Guid userId,
        Guid linkId,
        bool isTenantAdmin,
        CancellationToken cancellationToken = default);
}

public interface ISmartHomeStateReporter
{
    Task ReportStateDeltaAsync(
        Guid tenantId,
        Guid deviceId,
        IReadOnlyDictionary<string, double> deltaMetrics,
        bool isOnline,
        string causeType,
        CancellationToken cancellationToken = default);

    Task RequestSyncForTenantAsync(
        Guid tenantId,
        CancellationToken cancellationToken = default);
}
