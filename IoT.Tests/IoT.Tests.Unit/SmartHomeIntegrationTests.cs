using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using IoT.Application.Commands.Commands;
using IoT.Application.Common.Interfaces;
using IoT.Application.SmartHome;
using IoT.Domain.Common;
using IoT.Domain.Entities;
using IoT.Domain.Enums;
using IoT.Domain.Repositories;
using IoT.Infrastructure.Security;
using IoT.Infrastructure.Services;
using MediatR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace IoT.Tests.IoT.Tests.Unit;

public sealed class SmartHomeIntegrationTests
{
    private static readonly Guid T1 = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public void EndpointMapper_ProjectsMultiChannelRelay_WithDisplayAsAndRoom_AndBlocksGpsAndTransitDevices()
    {
        var fourChSwitch = Device.Create(T1, "RELAY4CH001", "AA:BB:CC:DD:EE:01", "Tablero Sala", "Relay-Wifi-4CH", "Vesis", "v0.0.15").Value;
        fourChSwitch.AssignCapability(CapabilityType.Switch);
        var attrs = new List<DeviceAttribute>
        {
            DeviceAttribute.Create(T1, fourChSwitch.Id, AttributeScope.Shared, "room", "\"Sala Principal\"").Value,
            DeviceAttribute.Create(T1, fourChSwitch.Id, AttributeScope.Shared, "display_as", "light").Value,
            DeviceAttribute.Create(T1, fourChSwitch.Id, AttributeScope.Shared, "channel_labels_json", "{\"1\":\"Lámpara Techo\",\"2\":\"Tira LED\"}").Value
        };
        var metrics = new Dictionary<string, double>
        {
            ["channel_count"] = 4,
            ["switch_1"] = 1,
            ["switch_2"] = 0
        };

        var projected = SmartHomeEndpointMapper.ProjectDeviceEndpoints(fourChSwitch, attrs, metrics);

        projected.Should().HaveCount(4);
        projected[0].EndpointId.Should().Be($"{fourChSwitch.Id:D}:ch:1");
        projected[0].DisplayName.Should().Be("Lámpara Techo");
        projected[0].RoomHint.Should().Be("Sala Principal");
        projected[0].ApplianceKind.Should().Be(SmartHomeApplianceKind.Light);
        projected[0].Traits.Should().Contain(SmartHomeTrait.OnOff);
        projected[2].DisplayName.Should().Be("Tablero Sala 3");

        // Seguridad física crítica: un GPS tracker vehicular con relé de corte de motor (GPS-ESP32) JAMÁS debe exponerse a voz
        var gpsWithFuelCut = Device.Create(T1, "GPSESP32001", "AA:BB:CC:DD:EE:02", "Camión Norte", "GPS-ESP32", "Vesis", "v0.0.11").Value;
        gpsWithFuelCut.AssignCapability(CapabilityType.Gps);
        gpsWithFuelCut.AssignCapability(CapabilityType.Switch);
        SmartHomeEndpointMapper.ProjectDeviceEndpoints(gpsWithFuelCut, null, null).Should().BeEmpty();

        // Validador NFC de transporte público (Toour / Fligo) también queda excluido
        var transitValidator = Device.Create(T1, "TOOUR001", "AA:BB:CC:DD:EE:03", "Autobús 14", "Toour-Validator", "Vesis", "1.0.5").Value;
        transitValidator.AssignCapability(CapabilityType.NfcTicket);
        SmartHomeEndpointMapper.ProjectDeviceEndpoints(transitValidator, null, null).Should().BeEmpty();

        // Sensor GLP_Presure se proyecta únicamente como Sensor de solo lectura (sin trait OnOff)
        var glpSensor = Device.Create(T1, "GLPS3001", "AA:BB:CC:DD:EE:04", "Tanque Gas Cocina", "GLP-Sensor-S3", "Vesis", "v1.0.2").Value;
        glpSensor.AssignCapability(CapabilityType.LevelTelemetry);
        glpSensor.AssignCapability(CapabilityType.Temperature);
        var glpEndpoints = SmartHomeEndpointMapper.ProjectDeviceEndpoints(glpSensor, null, new Dictionary<string, double>
        {
            ["gas_level"] = 74.5,
            ["temperature"] = 27.3
        });

        glpEndpoints.Should().ContainSingle();
        glpEndpoints[0].ApplianceKind.Should().Be(SmartHomeApplianceKind.Sensor);
        glpEndpoints[0].Traits.Should().NotContain(SmartHomeTrait.OnOff);
        glpEndpoints[0].Traits.Should().Contain(new[] { SmartHomeTrait.TemperatureSensor, SmartHomeTrait.LevelSensor });
    }

    [Fact]
    public async Task PlatformService_ExecuteCommands_DispatchesSetPowerWithAllowOfflineQueueingFalse_AndHandlesOffline()
    {
        var relay = Device.Create(T1, "B81B05BBBC2C", "B8:1B:05:BB:BC:2C", "Luz Dormitorio", "Relay-Wifi", "Vesis", "v0.0.15").Value;
        relay.AssignCapability(CapabilityType.Switch);
        relay.RecordHeartbeat(DateTime.UtcNow);

        var devices = new Mock<IDeviceRepository>();
        devices.Setup(r => r.GetByIdAsync(relay.Id, It.IsAny<CancellationToken>())).ReturnsAsync(relay);

        var cache = new Mock<IStateCacheService>();
        cache.Setup(c => c.UpdateDeviceMetricsShadowAsync(
                T1,
                relay.Id,
                It.IsAny<IReadOnlyDictionary<string, double>>(),
                It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, double> { ["switch_1"] = 1d });

        SendCommandToDeviceCommand? capturedCmd = null;
        var sender = new Mock<ISender>();
        sender.Setup(s => s.Send(It.IsAny<SendCommandToDeviceCommand>(), It.IsAny<CancellationToken>()))
            .Callback<IRequest<Result<Guid>>, CancellationToken>((req, _) => capturedCmd = (SendCommandToDeviceCommand)req)
            .ReturnsAsync(Result<Guid>.Success(Guid.NewGuid()));

        var service = new SmartHomePlatformService(
            devices.Object,
            cache.Object,
            sender.Object,
            NullLogger<SmartHomePlatformService>.Instance);

        var outcomes = await service.ExecuteCommandsAsync(
            T1,
            "GoogleHome:ana",
            new[] { new SmartHomeCommandRequest(relay.Id.ToString("D"), "OnOff", true, "req-123") });

        outcomes.Should().ContainSingle();
        outcomes[0].Status.Should().Be(SmartHomeCommandOutcomeStatus.Success);
        outcomes[0].UpdatedState!.IsOn.Should().BeTrue();
        capturedCmd.Should().NotBeNull();
        capturedCmd!.AllowOfflineQueueing.Should().BeFalse();
        capturedCmd.CommandName.Should().Be("SET_POWER");
        capturedCmd.PayloadJson.Should().Contain("\"channel\":1").And.Contain("\"state\":\"on\"");

        // Cuando el equipo está Offline, debe devolver DeviceOffline sin encolar
        sender.Setup(s => s.Send(It.IsAny<SendCommandToDeviceCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<Guid>.Failure(new Error("Device.Offline", "Device is currently Offline.")));

        var offlineOutcome = await service.ExecuteCommandsAsync(
            T1,
            "Alexa:ana",
            new[] { new SmartHomeCommandRequest(relay.Id.ToString("D"), "OnOff", false, "req-124") });

        offlineOutcome.Should().ContainSingle();
        offlineOutcome[0].Status.Should().Be(SmartHomeCommandOutcomeStatus.DeviceOffline);
        offlineOutcome[0].ErrorCode.Should().Be("deviceOffline");
    }

    [Fact]
    public async Task OAuthService_EnforcesRedirectAllowlist_PkceS256_TokenRotation_AndReplayRevocation()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:SecretKey"] = "unit-test-secret-key-at-least-32-characters-long!",
                ["Jwt:Issuer"] = "IoT-SaaS-Platform",
                ["SmartHome:GoogleHome:ProjectId"] = "vesis-home-123",
                ["SmartHome:Clients:GoogleHome:ClientId"] = "iot-google-home",
                ["SmartHome:Clients:GoogleHome:ClientSecret"] = "super-secret-google-client-key-2026"
            })
            .Build();

        var tenant = Tenant.CreateWithId(T1, "Hogar Ana", "HOGAR-ANA").Value;
        var rootCustomer = Customer.Create(T1, "Hogar Ana", null, "ROOT").Value;
        var user = User.Create(T1, "ana@ejemplo.com", "ana@ejemplo.com", "HASH", "Ana Gómez", "Admin").Value;
        user.AssignToCustomer(rootCustomer.Id);

        SmartHomeAccountLink? storedLink = null;
        var codes = new Dictionary<string, SmartHomeOAuthAuthorizationCode>();
        var refreshTokens = new Dictionary<string, SmartHomeRefreshToken>();

        var repo = new Mock<ISmartHomeRepository>();
        repo.Setup(r => r.GetLinkByUserAndProviderAsync(T1, user.Id, SmartHomeProvider.GoogleHome, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => storedLink);
        repo.Setup(r => r.GetLinkByIdSystemAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => storedLink?.Id == id ? storedLink : null);
        repo.Setup(r => r.AddLinkAsync(It.IsAny<SmartHomeAccountLink>(), It.IsAny<CancellationToken>()))
            .Callback<SmartHomeAccountLink, CancellationToken>((l, _) => storedLink = l);
        repo.Setup(r => r.AddAuthorizationCodeAsync(It.IsAny<SmartHomeOAuthAuthorizationCode>(), It.IsAny<CancellationToken>()))
            .Callback<SmartHomeOAuthAuthorizationCode, CancellationToken>((c, _) => codes[c.CodeHash] = c);
        repo.Setup(r => r.GetAuthorizationCodeByHashSystemAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string h, CancellationToken _) => codes.TryGetValue(h, out var c) ? c : null);
        repo.Setup(r => r.AddRefreshTokenAsync(It.IsAny<SmartHomeRefreshToken>(), It.IsAny<CancellationToken>()))
            .Callback<SmartHomeRefreshToken, CancellationToken>((t, _) => refreshTokens[t.TokenHash] = t);
        repo.Setup(r => r.GetRefreshTokenByHashSystemAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string h, CancellationToken _) => refreshTokens.TryGetValue(h, out var t) ? t : null);
        repo.Setup(r => r.RevokeTokensForLinkSystemAsync(T1, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, Guid, CancellationToken>((_, linkId, _) =>
            {
                foreach (var tok in refreshTokens.Values.Where(x => x.AccountLinkId == linkId))
                {
                    tok.Revoke();
                }
            })
            .Returns(Task.CompletedTask);

        var users = new Mock<IUserRepository>();
        users.Setup(r => r.GetByIdSystemAsync(T1, user.Id, It.IsAny<CancellationToken>())).ReturnsAsync(user);
        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(r => r.GetByIdAsync(T1, It.IsAny<CancellationToken>())).ReturnsAsync(tenant);
        var customers = new Mock<ICustomerRepository>();
        customers.Setup(r => r.GetByIdAsync(rootCustomer.Id, It.IsAny<CancellationToken>())).ReturnsAsync(rootCustomer);

        var oauth = new SmartHomeOAuthService(
            repo.Object,
            users.Object,
            tenants.Object,
            customers.Object,
            Mock.Of<IAuditLogRepository>(),
            Mock.Of<IUnitOfWork>(),
            config,
            NullLogger<SmartHomeOAuthService>.Instance);

        // 1. Open-redirect a un dominio malicioso es rechazado fail-closed
        oauth.ValidateAuthorizeRequest(
                "iot-google-home",
                "https://evil.attacker.example/callback",
                "code",
                "csrf-state-123")
            .IsFailure.Should().BeTrue();

        // 2. Redirect oficial de Google Home + PKCE S256
        const string validRedirect = "https://oauth-redirect.googleusercontent.com/r/vesis-home-123";
        const string codeVerifier = "pkce-verifier-random-string-with-high-entropy-1234567890";
        string codeChallenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        var approved = await oauth.ApproveAuthorizationAsync(
            T1,
            user.Id,
            rootCustomer.Id,
            "iot-google-home",
            validRedirect,
            "smarthome",
            "state-xyz",
            codeChallenge,
            "S256");

        approved.IsSuccess.Should().BeTrue();
        var callbackUri = new Uri(approved.Value);
        string rawCode = ExtractQueryParam(callbackUri.Query, "code");
        rawCode.Should().NotBeNullOrWhiteSpace();

        // 3. Intercambio con code_verifier incorrecto falla sin emitir tokens
        var badPkce = await oauth.ExchangeTokenAsync(new SmartHomeTokenExchangeRequest(
            "authorization_code",
            "iot-google-home",
            "super-secret-google-client-key-2026",
            Code: rawCode,
            RedirectUri: validRedirect,
            CodeVerifier: "wrong-verifier"));
        badPkce.IsFailure.Should().BeTrue();

        // 4. Intercambio válido emite access_token (aud = IoT-SmartHome) + refresh_token
        var exchanged = await oauth.ExchangeTokenAsync(new SmartHomeTokenExchangeRequest(
            "authorization_code",
            "iot-google-home",
            "super-secret-google-client-key-2026",
            Code: rawCode,
            RedirectUri: validRedirect,
            CodeVerifier: codeVerifier));
        exchanged.IsSuccess.Should().BeTrue();

        var principal = await oauth.ValidateSmartHomeAccessTokenAsync(exchanged.Value.AccessToken);
        principal.Should().NotBeNull();
        principal!.TenantId.Should().Be(T1);
        principal.UserId.Should().Be(user.Id);
        principal.Provider.Should().Be(SmartHomeProvider.GoogleHome);

        // 5. Rotación de refresh_token funciona una vez, y si se intenta reusar el refresh_token viejo revoca todo el vínculo (RFC 6819)
        var rotated = await oauth.ExchangeTokenAsync(new SmartHomeTokenExchangeRequest(
            "refresh_token",
            "iot-google-home",
            "super-secret-google-client-key-2026",
            RefreshToken: exchanged.Value.RefreshToken));
        rotated.IsSuccess.Should().BeTrue();
        rotated.Value.RefreshToken.Should().NotBe(exchanged.Value.RefreshToken);

        var replayAttempt = await oauth.ExchangeTokenAsync(new SmartHomeTokenExchangeRequest(
            "refresh_token",
            "iot-google-home",
            "super-secret-google-client-key-2026",
            RefreshToken: exchanged.Value.RefreshToken));
        replayAttempt.IsFailure.Should().BeTrue();

        // Tras detectar el replay, incluso el access_token emitido previamente queda invalidado porque el AccountLink fue revocado
        (await oauth.ValidateSmartHomeAccessTokenAsync(rotated.Value.AccessToken)).Should().BeNull();
    }

    [Fact]
    public void TokenProtector_EncryptsAndDecryptsAcrossProcesses_AndRejectsTamperedOrSwappedLinkPayload()
    {
        const string secretA = "shared-master-secret-between-api-and-worker-2026!";
        const string secretB = "different-master-secret-must-fail-decryption-2026!";
        const string rawRefreshToken = "Atzr|IwEBIAlexaEventGatewayRefreshTokenSampleValue123456";
        var linkId = Guid.NewGuid();
        var otherLinkId = Guid.NewGuid();

        string cipher = SmartHomeTokenProtector.Protect(rawRefreshToken, secretA, linkId);
        cipher.Should().NotBeNullOrWhiteSpace().And.NotContain(rawRefreshToken);

        SmartHomeTokenProtector.Unprotect(cipher, secretA, linkId).Should().Be(rawRefreshToken);
        SmartHomeTokenProtector.Unprotect(cipher, secretB, linkId).Should().BeNull();
        SmartHomeTokenProtector.Unprotect(cipher, secretA, otherLinkId).Should().BeNull();

        byte[] rawBytes = Convert.FromBase64String(cipher);
        rawBytes[^1] ^= 0x5A;
        string tampered = Convert.ToBase64String(rawBytes);
        SmartHomeTokenProtector.Unprotect(tampered, secretA, linkId).Should().BeNull();
    }

    private static string ExtractQueryParam(string query, string key)
    {
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && kv[0] == key)
            {
                return Uri.UnescapeDataString(kv[1]);
            }
        }
        return string.Empty;
    }
}
