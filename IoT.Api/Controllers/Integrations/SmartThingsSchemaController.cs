using System.Text.Json;
using IoT.Application.Common.Interfaces;
using IoT.Domain.Entities;
using IoT.Domain.Repositories;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IoT.Api.Controllers.Integrations;

/// <summary>
/// Adaptador Samsung SmartThings Schema Cloud-to-Cloud (<c>st-schema</c>).
/// </summary>
[ApiController]
[Route("integrations/smartthings")]
public sealed class SmartThingsSchemaController : ControllerBase
{
    private readonly ISmartHomeOAuthService _oauthService;
    private readonly ISmartHomePlatformService _platformService;
    private readonly ITenantContext _tenantContext;
    private readonly ICustomerRepository _customerRepository;

    public SmartThingsSchemaController(
        ISmartHomeOAuthService oauthService,
        ISmartHomePlatformService platformService,
        ITenantContext tenantContext,
        ICustomerRepository customerRepository)
    {
        _oauthService = oauthService;
        _platformService = platformService;
        _tenantContext = tenantContext;
        _customerRepository = customerRepository;
    }

    [HttpPost("fulfillment")]
    [AllowAnonymous]
    public async Task<IActionResult> Fulfillment([FromBody] JsonElement root, CancellationToken cancellationToken)
    {
        var headers = root.TryGetProperty("headers", out var hdr) && hdr.ValueKind == JsonValueKind.Object ? hdr : default;
        string interactionType = headers.ValueKind == JsonValueKind.Object && headers.TryGetProperty("interactionType", out var itp)
            ? itp.GetString() ?? string.Empty
            : string.Empty;
        string requestId = headers.ValueKind == JsonValueKind.Object && headers.TryGetProperty("requestId", out var rip)
            ? rip.GetString() ?? Guid.NewGuid().ToString("D")
            : Guid.NewGuid().ToString("D");

        string? token = null;
        if (root.TryGetProperty("authentication", out var auth) &&
            auth.ValueKind == JsonValueKind.Object &&
            auth.TryGetProperty("token", out var tokProp))
        {
            token = tokProp.GetString();
        }
        token ??= SmartHomeRequestAuthenticator.ExtractBearerHeader(Request);

        var principal = await SmartHomeRequestAuthenticator.AuthenticateAndBindTenantAsync(
            token,
            SmartHomeProvider.SmartThings,
            _oauthService,
            _tenantContext,
            _customerRepository,
            cancellationToken);

        if (principal is null)
        {
            return Unauthorized(new
            {
                headers = new { schema = "st-schema", version = "1.0", interactionType = "interactionResult", requestId },
                globalError = new { errorEnum = "INVALID-TOKEN", detail = "Invalid or expired OAuth 2.0 token." }
            });
        }

        if (interactionType == "discoveryRequest")
        {
            var endpoints = await _platformService.DiscoverEndpointsAsync(principal.TenantId, cancellationToken);
            var devices = endpoints.Select(ep => new
            {
                externalDeviceId = ep.EndpointId,
                friendlyName = ep.DisplayName,
                manufacturerInfo = new
                {
                    manufacturerName = ep.Manufacturer,
                    modelName = ep.Model,
                    hwVersion = "1.0",
                    swVersion = ep.FirmwareVersion ?? "1.0.0"
                },
                deviceContext = new
                {
                    roomName = ep.RoomHint ?? string.Empty,
                    categories = new[] { ep.ApplianceKind == SmartHomeApplianceKind.Light ? "light" : "switch" }
                },
                deviceHandlerType = ep.ApplianceKind == SmartHomeApplianceKind.Sensor
                    ? "c2c-humidity-temp-sensor"
                    : "c2c-switch"
            }).ToList();

            return Ok(new
            {
                headers = new { schema = "st-schema", version = "1.0", interactionType = "discoveryResponse", requestId },
                devices
            });
        }

        if (interactionType == "stateRefreshRequest")
        {
            var ids = new List<string>();
            if (root.TryGetProperty("devices", out var devs) && devs.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in devs.EnumerateArray())
                {
                    if (d.TryGetProperty("externalDeviceId", out var eid) && !string.IsNullOrWhiteSpace(eid.GetString()))
                    {
                        ids.Add(eid.GetString()!);
                    }
                }
            }

            var states = await _platformService.QueryStatesAsync(principal.TenantId, ids, cancellationToken);
            var deviceState = ids.Select(id =>
            {
                states.TryGetValue(id, out var st);
                bool online = st?.IsOnline ?? false;
                var stList = new List<object>
                {
                    new
                    {
                        component = "main",
                        capability = "st.healthCheck",
                        attribute = "healthStatus",
                        value = online ? "online" : "offline"
                    }
                };
                if (st?.IsOn.HasValue == true)
                {
                    stList.Add(new
                    {
                        component = "main",
                        capability = "st.switch",
                        attribute = "switch",
                        value = st.IsOn.Value ? "on" : "off"
                    });
                }
                return new { externalDeviceId = id, states = stList };
            }).ToList();

            return Ok(new
            {
                headers = new { schema = "st-schema", version = "1.0", interactionType = "stateRefreshResponse", requestId },
                deviceState
            });
        }

        if (interactionType == "commandRequest")
        {
            var requests = new List<SmartHomeCommandRequest>();
            if (root.TryGetProperty("devices", out var devs) && devs.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in devs.EnumerateArray())
                {
                    string? extId = d.TryGetProperty("externalDeviceId", out var eid) ? eid.GetString() : null;
                    if (string.IsNullOrWhiteSpace(extId) ||
                        !d.TryGetProperty("commands", out var cmds) ||
                        cmds.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var c in cmds.EnumerateArray())
                    {
                        string? cmdName = c.TryGetProperty("command", out var cp) ? cp.GetString() : null;
                        if (cmdName is "on" or "off")
                        {
                            requests.Add(new SmartHomeCommandRequest(extId!, "OnOff", cmdName == "on", requestId));
                        }
                    }
                }
            }

            var outcomes = await _platformService.ExecuteCommandsAsync(
                principal.TenantId,
                $"SmartThings:{principal.Username}",
                requests,
                cancellationToken);

            var results = outcomes.Select<SmartHomeCommandOutcome, object>(o =>
            {
                if (o.Status == SmartHomeCommandOutcomeStatus.Success)
                {
                    return new
                    {
                        externalDeviceId = o.EndpointId,
                        states = new object[]
                        {
                            new
                            {
                                component = "main",
                                capability = "st.switch",
                                attribute = "switch",
                                value = (o.UpdatedState?.IsOn ?? false) ? "on" : "off"
                            }
                        }
                    };
                }

                return new
                {
                    externalDeviceId = o.EndpointId,
                    deviceError = new[]
                    {
                        new
                        {
                            errorEnum = o.Status == SmartHomeCommandOutcomeStatus.DeviceOffline ? "DEVICE-OFFLINE" : "DEVICE-UNAVAILABLE",
                            detail = o.ErrorCode ?? "Execution failed"
                        }
                    }
                };
            }).ToList();

            return Ok(new
            {
                headers = new { schema = "st-schema", version = "1.0", interactionType = "commandResponse", requestId },
                deviceState = results
            });
        }

        if (interactionType == "grantCallbackAccess")
        {
            string? tokenUrl = null;
            string? stateUrl = null;
            string? code = null;
            string? clientId = null;

            if (root.TryGetProperty("callbackUrls", out var urls) && urls.ValueKind == JsonValueKind.Object)
            {
                tokenUrl = urls.TryGetProperty("oauthToken", out var tu) ? tu.GetString() : null;
                stateUrl = urls.TryGetProperty("stateCallback", out var su) ? su.GetString() : null;
            }
            if (root.TryGetProperty("callbackAuthentication", out var cbAuth) && cbAuth.ValueKind == JsonValueKind.Object)
            {
                code = cbAuth.TryGetProperty("code", out var cp) ? cp.GetString() : null;
                clientId = cbAuth.TryGetProperty("clientId", out var cip) ? cip.GetString() : null;
            }

            await _oauthService.StoreSmartThingsCallbackGrantAsync(
                principal.AccountLinkId,
                tokenUrl,
                stateUrl,
                code,
                clientId,
                cancellationToken);
            return Ok(new { });
        }

        if (interactionType == "interactionDeleted")
        {
            await _oauthService.DisconnectProviderAsync(
                principal.TenantId,
                principal.UserId,
                SmartHomeProvider.SmartThings,
                cancellationToken);
            return Ok(new { });
        }

        return BadRequest(new { error = "Unsupported SmartThings interactionType" });
    }
}
