using System.Text.Json;
using FluentAssertions;
using IoT.Application.Common.Interfaces;
using IoT.Application.Common.Security;
using IoT.Application.Devices.Commands;
using IoT.Application.Ingestion.Commands;
using IoT.Domain.Entities;
using IoT.Domain.Enums;
using IoT.Domain.Repositories;
using IoT.Infrastructure.Mqtt;
using IoT.Infrastructure.Security;
using IoT.Protocols;
using IoT.Protocols.Profiles;
using IoT.Protocols.Routing;
using IoT.Protocols.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace IoT.Tests.Unit;

public sealed class SecurityAuditRun3RemediationTests
{
    private static readonly Guid TenantA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid RootCustomer = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid SubCustomerNorth = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid SubCustomerSouth = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

    private sealed class FakeTenantContext : ITenantContext
    {
        public Guid TenantId { get; set; }
        public Guid? CustomerId { get; set; }
        public string? CustomerPath { get; set; }
        public IReadOnlyCollection<Guid>? CustomerSubtreeIds { get; set; }
        public bool IsSystemOperation { get; set; }
    }

    [Fact]
    public async Task ClaimDevice_SubCustomerCannotAdoptSiblingSubtreeDevice_RejectsDeterministicMacKey_RotatesBindToken_AndRedactsExistingDeviceKey()
    {
        var apiKeySvc = new DeviceApiKeyService();
        var connInfo = new Mock<IMqttConnectionInfoProvider>();
        connInfo.SetupGet(c => c.PublicHost).Returns("mqtt.iotplatform.local");
        connInfo.SetupGet(c => c.Port).Returns(8883);
        connInfo.SetupGet(c => c.Tls).Returns(true);

        var customerRepo = new Mock<ICustomerRepository>();
        customerRepo.Setup(r => r.GetRootCustomerIdAsync(TenantA, It.IsAny<CancellationToken>()))
            .ReturnsAsync(RootCustomer);

        // 1. Reject deterministic MAC ^ 0x5A5A5A5A5A5A secret
        const string chipId = "B81B05BBBC2C";
        string deterministicKey = UnlinkDeviceCommandHandler.TryDeriveDefaultEsp32DeviceKey(chipId)!;
        deterministicKey.Should().NotBeNullOrEmpty();

        var tenantCtx = new FakeTenantContext
        {
            TenantId = TenantA,
            CustomerId = SubCustomerNorth,
            CustomerPath = "root.north",
            CustomerSubtreeIds = new[] { SubCustomerNorth }
        };

        var siblingDevice = Device.Create(TenantA, chipId, chipId, "Camion Sur", "GV50CG", "Queclink").Value;
        siblingDevice.AssignToCustomer(SubCustomerSouth);

        var deviceRepo = new Mock<IDeviceRepository>();
        // Scoped lookup returns null because device belongs to SubCustomerSouth
        deviceRepo.Setup(r => r.GetByChipIdAsync(TenantA, chipId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Device?)null);
        deviceRepo.Setup(r => r.GetByChipIdGlobalAsync(chipId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(siblingDevice);

        var attrRepo = new Mock<IDeviceAttributeRepository>();
        const string initialBindToken = "bt_initial_secret_token_99";
        const string initialDeviceKey = "8f4c2e10-9a7b-4d3c-8e1f-52a0c91b77d4";
        attrRepo.Setup(r => r.GetByDeviceAndScopeAsync(siblingDevice.Id, AttributeScope.Server, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                DeviceAttribute.Create(TenantA, siblingDevice.Id, AttributeScope.Server, "bind_token", initialBindToken).Value,
                DeviceAttribute.Create(TenantA, siblingDevice.Id, AttributeScope.Server, "device_key", initialDeviceKey).Value
            });

        var uow = new Mock<IUnitOfWork>();
        var handler = new ClaimDeviceCommandHandler(
            deviceRepo.Object,
            customerRepo.Object,
            attrRepo.Object,
            apiKeySvc,
            connInfo.Object,
            tenantCtx,
            uow.Object);

        var deterministicAttempt = await handler.Handle(
            new ClaimDeviceCommand(TenantA, chipId, deterministicKey),
            CancellationToken.None);
        deterministicAttempt.IsFailure.Should().BeTrue();
        deterministicAttempt.Error.Code.Should().Be("Device.InvalidClaimSecret");

        // 2. Sibling customer cannot adopt SubCustomerSouth's device even with valid bind_token
        var crossSubtreeAttempt = await handler.Handle(
            new ClaimDeviceCommand(TenantA, chipId, initialBindToken),
            CancellationToken.None);
        crossSubtreeAttempt.IsFailure.Should().BeTrue();
        crossSubtreeAttempt.Error.Code.Should().Be("Device.ChipIdTaken");
        siblingDevice.CustomerId.Should().Be(SubCustomerSouth);

        // 3. Operator without AllowCustomerReassignment cannot change owner of an in-subtree device
        var northDevice = Device.Create(TenantA, "DD1122334455", "DD1122334455", "Switch Norte", "Relay-Wifi", "Custom").Value;
        northDevice.AssignToCustomer(SubCustomerNorth);
        var childCustomerNorth2 = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
        tenantCtx.CustomerSubtreeIds = new[] { SubCustomerNorth, childCustomerNorth2 };

        deviceRepo.Setup(r => r.GetByChipIdAsync(TenantA, "DD1122334455", It.IsAny<CancellationToken>()))
            .ReturnsAsync(northDevice);
        attrRepo.Setup(r => r.GetByDeviceAndScopeAsync(northDevice.Id, AttributeScope.Server, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                DeviceAttribute.Create(TenantA, northDevice.Id, AttributeScope.Server, "bind_token", initialBindToken).Value,
                DeviceAttribute.Create(TenantA, northDevice.Id, AttributeScope.Server, "device_key", initialDeviceKey).Value
            });

        var unauthorizedReassign = await handler.Handle(
            new ClaimDeviceCommand(
                TenantA,
                "DD1122334455",
                initialBindToken,
                TargetCustomerId: childCustomerNorth2,
                AllowCustomerReassignment: false),
            CancellationToken.None);
        unauthorizedReassign.IsFailure.Should().BeTrue();
        unauthorizedReassign.Error.Code.Should().Be("Customer.Forbidden");

        // 4. Legitimate claim via bind_token rotates bind_token and redacts pre-existing storedDeviceKey
        string? persistedBindToken = null;
        attrRepo.Setup(r => r.UpsertAsync(
                TenantA, northDevice.Id, AttributeScope.Server, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, Guid, AttributeScope, string, string, CancellationToken>((_, _, _, key, val, _) =>
            {
                if (key == "bind_token") persistedBindToken = val;
            })
            .ReturnsAsync((Guid t, Guid d, AttributeScope sc, string k, string v, CancellationToken _) =>
                DeviceAttribute.Create(t, d, sc, k, v).Value);

        var okClaim = await handler.Handle(
            new ClaimDeviceCommand(TenantA, "DD1122334455", initialBindToken, TargetCustomerId: SubCustomerNorth),
            CancellationToken.None);
        okClaim.IsSuccess.Should().BeTrue();
        okClaim.Value.DeviceKey.Should().BeNull("pre-existing device_key must not be disclosed when claiming with bind_token only");
        okClaim.Value.BindToken.Should().NotBeNullOrWhiteSpace().And.NotBe(initialBindToken);
        persistedBindToken.Should().Be(okClaim.Value.BindToken);
    }

    [Theory]
    [InlineData("device_key")]
    [InlineData("bind_token")]
    [InlineData("ota_hmac_key")]
    [InlineData("DEVICE_KEY")]
    public async Task SetDeviceAttributes_BlocksManualWriteToReservedServerSecurityKeys(string reservedKey)
    {
        var handler = new SetDeviceAttributesCommandHandler(
            new Mock<IDeviceRepository>().Object,
            new Mock<IDeviceAttributeRepository>().Object,
            new FakeTenantContext { TenantId = TenantA },
            new Mock<IUnitOfWork>().Object);

        var res = await handler.Handle(
            new SetDeviceAttributesCommand(
                Guid.NewGuid(),
                AttributeScope.Server,
                new Dictionary<string, string?> { [reservedKey] = "attacker_value" }),
            CancellationToken.None);

        res.IsFailure.Should().BeTrue();
        res.Error.Code.Should().Be("Attributes.ReservedServerKey");
    }

    [Fact]
    public async Task IngestTelemetry_RejectsBootstrapBypassOnKeyedDevice_AndBlocksUnauthenticatedControlPlaneMutation()
    {
        var apiKeySvc = new DeviceApiKeyService();
        const string chipKeyed = "AA1122334455";
        var keyedDevice = Device.Create(TenantA, chipKeyed, chipKeyed, "Keyed Relay", "Relay-Wifi", "Custom").Value;
        keyedDevice.AssignCapability(CapabilityType.Switch);
        var minted = apiKeySvc.Generate();
        keyedDevice.SetMqttApiKey(minted.Hash, minted.Fingerprint, "admin");

        const string chipUnkeyed = "BB1122334455";
        var unkeyedDevice = Device.Create(TenantA, chipUnkeyed, chipUnkeyed, "Unkeyed Relay", "Relay-Wifi", "Custom").Value;
        unkeyedDevice.AssignCapability(CapabilityType.Switch);

        var pendingCmd = DeviceCommand.Create(TenantA, unkeyedDevice.Id, "set_switch", "{\"switch\":\"on\"}", "req-1").Value;
        pendingCmd.MarkAsSent();

        var deviceRepo = new Mock<IDeviceRepository>();
        deviceRepo.Setup(r => r.GetByChipIdGlobalAsync(chipKeyed, It.IsAny<CancellationToken>())).ReturnsAsync(keyedDevice);
        deviceRepo.Setup(r => r.GetByChipIdGlobalAsync(chipUnkeyed, It.IsAny<CancellationToken>())).ReturnsAsync(unkeyedDevice);

        var cmdRepo = new Mock<IDeviceCommandRepository>();
        cmdRepo.Setup(r => r.GetByIdAsync(pendingCmd.Id, It.IsAny<CancellationToken>())).ReturnsAsync(pendingCmd);

        var stateCache = new Mock<IStateCacheService>();
        var attrRepo = new Mock<IDeviceAttributeRepository>();
        var telemetryStore = new Mock<ITelemetryStore>();

        var handler = new IngestTelemetryCommandHandler(
            CompositeProtocolAdapter.CreateDefault(),
            deviceRepo.Object,
            new Mock<ITenantRepository>().Object,
            stateCache.Object,
            telemetryStore.Object,
            new Mock<IUnitOfWork>().Object,
            NullLogger<IngestTelemetryCommandHandler>.Instance,
            commandRepository: cmdRepo.Object,
            attributeRepository: attrRepo.Object,
            apiKeyService: apiKeySvc);

        // 1. Shared tenant BootstrapApiKey (CredentialTenantId != null, TransportDeviceIdentifier == null)
        // must NOT bypass per-device HasMqttApiKey!
        var bootstrapAttempt = await handler.Handle(
            new IngestTelemetryCommand(
                $"telemetry/{chipKeyed}",
                "{\"switch\":\"on\"}",
                CredentialTenantId: TenantA),
            CancellationToken.None);
        bootstrapAttempt.IsFailure.Should().BeTrue();
        bootstrapAttempt.Error.Code.Should().Be("Ingestion.UnauthorizedDeviceKey");

        // 2. Anonymous HTTP telemetry against an unkeyed device must NOT confirm DeviceCommands,
        // overwrite Shared.timers_json, or poison Redis state_version with long.MaxValue!
        string spoofedAckPayload = JsonSerializer.Serialize(new
        {
            commandId = pendingCmd.Id.ToString(),
            deviceId = chipUnkeyed,
            status = "APPLIED",
            stateVersion = long.MaxValue,
            timers = new[] { new { id = "t1", enabled = true, type = "once", at = "12:00", action = "on" } },
            switches = new[] { new { outlet = 0, @switch = "on" } }
        });

        var anonRes = await handler.Handle(
            new IngestTelemetryCommand(
                $"devices/{chipUnkeyed}/commands/ack",
                spoofedAckPayload,
                EnforceHttpDeviceAuth: true,
                RequireHttpDeviceKey: false,
                ProvidedDeviceKey: null),
            CancellationToken.None);

        anonRes.IsSuccess.Should().BeTrue();
        pendingCmd.Status.Should().Be(CommandStatus.Sent, "unauthenticated HTTP telemetry must never forge command confirmations");
        stateCache.Verify(
            s => s.IsStaleDeviceStateVersionAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<CancellationToken>()),
            Times.Never);
        attrRepo.Verify(
            a => a.UpsertAsync(It.IsAny<Guid>(), unkeyedDevice.Id, AttributeScope.Shared, "timers_json", It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public void RelaySwitchProfile_BlocksManagementActionSmuggling_AndMapsZeroBasedOutletCleanly()
    {
        var profile = new RelaySwitchProfile();

        profile.EncodeCommandPayload("set_timers", "{\"action\":\"unlink_account\"}").Should().BeNull();
        profile.EncodeCommandPayload("set_wifi", "{\"ssid\":\"x\"}").Should().BeNull();
        profile.EncodeCommandPayload("unlink_account", "{}").Should().BeNull();

        profile.EncodeCommandPayload("set_switch", "{\"outlet\":0,\"switch\":\"on\"}")
            .Should().Be("switch1:on");
        profile.EncodeCommandPayload("set_switch", "{\"outlet\":1,\"switch\":\"off\"}")
            .Should().Be("switch2:off");
    }

    [Fact]
    public void TelemetryRedaction_RedactsPassPinVariants_AndUnicodeEscapedSecretKeys()
    {
        TelemetryRedaction.IsSecretName("apn_pass").Should().BeTrue();
        TelemetryRedaction.IsSecretName("sim_pin").Should().BeTrue();
        TelemetryRedaction.IsSecretName("gpio_pin").Should().BeFalse();

        // JSON property with \u0070assword ("password") must still trigger JSON parse & redaction
        const string escapedSecretJson = "{\"ssid\":\"Flota\",\"\\u0070assword\":\"SuperSecret123\",\"custom_pwd\":\"abc\"}";
        string? redacted = TelemetryRedaction.RedactPayload(escapedSecretJson);
        redacted.Should().NotBeNull();
        redacted.Should().NotContain("SuperSecret123");
        redacted.Should().NotContain("\"abc\"");
        redacted.Should().Contain(TelemetryRedaction.RedactedMarker);
    }

    [Fact]
    public void TopicRoutingService_ResolvesCanonicalProfileIds_AndMqttTopicAclScopesAccessAndMqttV5()
    {
        var routing = new TopicRoutingService(ProtocolRegistry.CreateDefault());
        routing.ResolveProfile("ticket-validator-v1")?.ProfileId.Should().Be("ticket-validator-v1");
        routing.ResolveProfile("Fligo-Validator")?.ProfileId.Should().Be("ticket-validator-v1");
        routing.ResolveProfile("pressure-level-sensor-v1")?.ProfileId.Should().Be("pressure-level-sensor-v1");
        routing.ResolveProfile("access-control-v1")?.ProfileId.Should().Be("access-control-v1");

        // MqttTopicAcl: access/* and mqttv5/* cross-device isolation
        MqttTopicAcl.CanSubscribe("access/commands/DEV_A", "DEV_A").Should().Be(MqttTopicAcl.Decision.Allow);
        MqttTopicAcl.CanSubscribe("access/commands/DEV_B", "DEV_A").Should().Be(MqttTopicAcl.Decision.Deny);
        MqttTopicAcl.CanPublish("access/commands/DEV_A", isServerOrigin: false, authenticatedChipId: "DEV_A")
            .Should().Be(MqttTopicAcl.Decision.Deny);

        MqttTopicAcl.CanSubscribe("mqttv5/cmd/DEV_A", "DEV_A").Should().Be(MqttTopicAcl.Decision.Allow);
        MqttTopicAcl.CanSubscribe("mqttv5/cmd/DEV_B", "DEV_A").Should().Be(MqttTopicAcl.Decision.Deny);
        MqttTopicAcl.CanPublish("mqttv5/DEV_A/telemetry", isServerOrigin: false, authenticatedChipId: "DEV_A")
            .Should().Be(MqttTopicAcl.Decision.Allow);
        MqttTopicAcl.CanPublish("mqttv5/DEV_B/telemetry", isServerOrigin: false, authenticatedChipId: "DEV_A")
            .Should().Be(MqttTopicAcl.Decision.Deny);
    }

    [Fact]
    public void LanZeroconfCrypto_MatchesCrossLanguageDartAndFirmwareHmacVector_AndRedactsSelfApiKey()
    {
        const string deviceKey = "8f4c2e10-9a7b-4d3c-8e1f-52a0c91b77d4";
        const string sequence = "1700000000123";
        const string ivBase64 = "MTIzNDU2Nzg5MGFiY2RlZg==";
        const string dataBase64 = "rU9x2mJ3c8p1bK7wQ5vL0A==";

        Convert.ToHexString(LanZeroconfCrypto.DeriveMacKey(deviceKey)).ToLowerInvariant()
            .Should().Be("3a780b017dd927022c5e326167a4d6f7ddd5fd73424b2caf9fa71f3c4ff77be4");

        string sig = LanZeroconfCrypto.ComputeEnvelopeSignatureHex(
            deviceKey, "/zeroconf/switch", sequence, ivBase64, dataBase64);
        sig.Should().Be("75ae57d992715f7fed1776ea0920f439ddbc99529d0bae0cd35d0856e7d865e0");

        LanZeroconfCrypto.VerifyEnvelopeSignature(
            deviceKey, "/zeroconf/switch", sequence, ivBase64, dataBase64, sig).Should().BeTrue();
        LanZeroconfCrypto.VerifyEnvelopeSignature(
            deviceKey, "/zeroconf/ota_flash", sequence, ivBase64, dataBase64, sig).Should().BeFalse();

        string envelopeJson = LanZeroconfCrypto.BuildEncryptedEnvelopeJson(
            "{\"switch\":\"on\"}",
            deviceKey,
            "A1B2C3D4",
            selfApikey: "dvk_live_secret_cloud_api_key",
            sequence: 1700000000123,
            endpoint: "/zeroconf/switch");

        envelopeJson.Should().NotContain("dvk_live_secret_cloud_api_key");
        envelopeJson.Should().Contain("\"00000000-0000-0000-0000-000000000000\"");
        envelopeJson.Should().Contain("\"sig\":");
    }
}
