using System.Text;
using System.Text.Json;
using FluentAssertions;
using IoT.Application.Commands.Commands;
using IoT.Application.Common.Interfaces;
using IoT.Domain.Entities;
using IoT.Domain.Enums;
using IoT.Domain.Repositories;
using IoT.Protocols.Contracts;
using IoT.Protocols.Dynamic;
using IoT.Protocols.Ota;
using IoT.Protocols.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace IoT.Tests.Unit;

public sealed class SecurityAuditRun2RemediationTests
{
    [Fact]
    public void ScriptableUplinkConverter_IgnoresNonFiniteNumbers_PreventingJsonSerializerCrash()
    {
        const string script = @"
            function decode(payload, topic, metadata) {
                return {
                    deviceId: 'ESP32_TEST_01',
                    telemetry: {
                        validTemp: 24.5,
                        nanMetric: NaN,
                        posInf: Infinity,
                        negInf: -Infinity
                    }
                };
            }";

        var converter = new ScriptableUplinkConverter("test-conv", script, _ => true);
        var msg = new TransportMessage
        {
            TopicOrRoute = "telemetry/test-conv",
            Payload = "{}",
            Headers = new Dictionary<string, string>()
        };

        var result = converter.ConvertUplink(msg);

        result.IsSuccess.Should().BeTrue();
        result.Value.NumericMetrics.Should().ContainKey("validTemp").WhoseValue.Should().Be(24.5);
        result.Value.NumericMetrics.Should().NotContainKey("nanMetric");
        result.Value.NumericMetrics.Should().NotContainKey("posInf");
        result.Value.NumericMetrics.Should().NotContainKey("negInf");

        var act = () => JsonSerializer.Serialize(result.Value.NumericMetrics);
        act.Should().NotThrow();
    }

    [Fact]
    public void OtaChunker_EmitsHmacSignatureAndTargetModel_WhenConfigured()
    {
        var firmware = new byte[1024];
        firmware[0] = OtaChunker.EspImageMagic;
        var keyBytes = Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef");

        var sha256 = OtaChunker.Sha256Hex(firmware);
        var hmac = OtaChunker.HmacSha256Hex(keyBytes, firmware);
        var payloadJson = OtaChunker.BuildChunkPayload(
            firmwareVersion: "v2.0.0",
            partIndex: 1,
            totalParts: 1,
            chunk: firmware,
            sha256Hex: sha256,
            timestampUtc: DateTime.UtcNow,
            hmacSigHex: hmac,
            targetModel: "ESP32_RELAY_WIFI");

        using var doc = JsonDocument.Parse(payloadJson);
        var details = doc.RootElement.GetProperty("Details");
        details.GetProperty("sha256").GetString().Should().Be(sha256);
        details.GetProperty("hmac_sig").GetString().Should().Be(hmac);
        details.GetProperty("target_model").GetString().Should().Be("ESP32_RELAY_WIFI");
    }

    [Fact]
    public void TelemetryRedaction_RedactsDeviceKeyBindTokenAndOtaHmacKey()
    {
        var attrs = new Dictionary<string, string>
        {
            ["device_key"] = "secret-aes-key",
            ["deviceKey"] = "secret-aes-key-2",
            ["ota_hmac_key"] = "secret-hmac",
            ["bind_token"] = "secret-bind",
            ["firmware_version"] = "1.0.5"
        };

        TelemetryRedaction.RedactAttributes(attrs);

        attrs["device_key"].Should().Be(TelemetryRedaction.RedactedMarker);
        attrs["deviceKey"].Should().Be(TelemetryRedaction.RedactedMarker);
        attrs["ota_hmac_key"].Should().Be(TelemetryRedaction.RedactedMarker);
        attrs["bind_token"].Should().Be(TelemetryRedaction.RedactedMarker);
        attrs["firmware_version"].Should().Be("1.0.5");
    }

    [Fact]
    public async Task AcknowledgeDeviceCommand_RejectsCommandOwnedByDifferentDeviceInSameTenant()
    {
        var tenantId = Guid.NewGuid();
        var actualOwnerDeviceId = Guid.NewGuid();
        var spoofedRouteDeviceId = Guid.NewGuid();

        var cmd = DeviceCommand.Create(tenantId, actualOwnerDeviceId, "Reboot", "{}", "admin@test.com").Value;

        var commandRepo = new Mock<IDeviceCommandRepository>();
        commandRepo.Setup(r => r.GetByIdAsync(cmd.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(cmd);

        var deviceRepo = new Mock<IDeviceRepository>();
        var uow = new Mock<IUnitOfWork>();

        var handler = new AcknowledgeDeviceCommandHandler(
            commandRepo.Object,
            deviceRepo.Object,
            uow.Object,
            NullLogger<AcknowledgeDeviceCommandHandler>.Instance);

        var result = await handler.Handle(
            new AcknowledgeDeviceCommand(
                CommandId: cmd.Id,
                ClientRequestId: null,
                Status: "Executed",
                TenantId: tenantId,
                ExpectedDeviceId: spoofedRouteDeviceId),
            CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error.Code.Should().Be("Command.NotFound");
        uow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AcknowledgeDeviceCommand_ResolvesTenantFromDeviceIdentifierWhenWorkerContextEmpty()
    {
        var tenantId = Guid.NewGuid();
        var device = Device.Create(tenantId, "AABBCCDDEEFF", "AA:BB:CC:DD:EE:FF", "Relay 01", "ESP32_RELAY_WIFI", "IoT").Value;
        var cmd = DeviceCommand.Create(tenantId, device.Id, "Switch", "{}", "admin@test.com", clientRequestId: "req-42").Value;

        var commandRepo = new Mock<IDeviceCommandRepository>();
        commandRepo.Setup(r => r.GetByClientRequestIdAsync(tenantId, "req-42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(cmd);

        var deviceRepo = new Mock<IDeviceRepository>();
        deviceRepo.Setup(r => r.GetByChipIdGlobalAsync("AABBCCDDEEFF", It.IsAny<CancellationToken>()))
            .ReturnsAsync(device);

        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var handler = new AcknowledgeDeviceCommandHandler(
            commandRepo.Object,
            deviceRepo.Object,
            uow.Object,
            NullLogger<AcknowledgeDeviceCommandHandler>.Instance);

        var result = await handler.Handle(
            new AcknowledgeDeviceCommand(
                CommandId: null,
                ClientRequestId: "req-42",
                Status: "Executed",
                DeviceIdentifier: "AABBCCDDEEFF",
                TenantId: null),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        cmd.Status.Should().Be(CommandStatus.Confirmed);
    }
}
