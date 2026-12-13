using System.Text.Json;
using IoT.Application.Common.Interfaces;
using IoT.Domain.Entities;
using IoT.Domain.Repositories;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IoT.Api.Controllers.Integrations;

/// <summary>
/// Adaptador oficial Google Home Cloud-to-Cloud (<c>SYNC</c>, <c>QUERY</c>, <c>EXECUTE</c>, <c>DISCONNECT</c>).
/// </summary>
[ApiController]
[Route("integrations/google")]
public sealed class GoogleFulfillmentController : ControllerBase
{
    private readonly ISmartHomeOAuthService _oauthService;
    private readonly ISmartHomePlatformService _platformService;
    private readonly ITenantContext _tenantContext;
    private readonly ICustomerRepository _customerRepository;

    public GoogleFulfillmentController(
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
    public async Task<IActionResult> Fulfillment([FromBody] JsonElement body, CancellationToken cancellationToken)
    {
        string? bearer = SmartHomeRequestAuthenticator.ExtractBearerHeader(Request);
        var principal = await SmartHomeRequestAuthenticator.AuthenticateAndBindTenantAsync(
            bearer,
            SmartHomeProvider.GoogleHome,
            _oauthService,
            _tenantContext,
            _customerRepository,
            cancellationToken);

        string requestId = body.TryGetProperty("requestId", out var rid) && rid.ValueKind == JsonValueKind.String
            ? rid.GetString() ?? Guid.NewGuid().ToString("D")
            : Guid.NewGuid().ToString("D");

        if (principal is null)
        {
            return Unauthorized(new
            {
                requestId,
                payload = new
                {
                    errorCode = "authExpired"
                }
            });
        }

        if (!body.TryGetProperty("inputs", out var inputs) ||
            inputs.ValueKind != JsonValueKind.Array ||
            inputs.GetArrayLength() == 0)
        {
            return BadRequest(new { requestId, payload = new { errorCode = "protocolError" } });
        }

        var firstInput = inputs[0];
        string intent = firstInput.TryGetProperty("intent", out var intentProp) && intentProp.ValueKind == JsonValueKind.String
            ? intentProp.GetString() ?? string.Empty
            : string.Empty;

        return intent switch
        {
            "action.devices.SYNC" => Ok(await HandleSyncAsync(requestId, principal, cancellationToken)),
            "action.devices.QUERY" => Ok(await HandleQueryAsync(requestId, principal, firstInput, cancellationToken)),
            "action.devices.EXECUTE" => Ok(await HandleExecuteAsync(requestId, principal, inputs, cancellationToken)),
            "action.devices.DISCONNECT" => Ok(await HandleDisconnectAsync(principal, cancellationToken)),
            _ => BadRequest(new { requestId, payload = new { errorCode = "notSupported" } })
        };
    }

    private async Task<object> HandleSyncAsync(
        string requestId,
        SmartHomeAuthenticatedPrincipal principal,
        CancellationToken cancellationToken)
    {
        var endpoints = await _platformService.DiscoverEndpointsAsync(principal.TenantId, cancellationToken);
        var googleDevices = endpoints.Select(ep =>
        {
            var traits = new List<string>();
            var attributes = new Dictionary<string, object?>();

            if (ep.Traits.Contains(SmartHomeTrait.OnOff))
            {
                traits.Add("action.devices.traits.OnOff");
            }

            if (ep.Traits.Contains(SmartHomeTrait.TemperatureSensor))
            {
                traits.Add("action.devices.traits.TemperatureControl");
                attributes["queryOnlyTemperatureControl"] = true;
                attributes["temperatureUnitForUX"] = "C";
            }

            if (traits.Count == 0)
            {
                traits.Add("action.devices.traits.SensorState");
            }

            var item = new Dictionary<string, object?>
            {
                ["id"] = ep.EndpointId,
                ["type"] = MapGoogleDeviceType(ep.ApplianceKind),
                ["traits"] = traits,
                ["name"] = new
                {
                    name = ep.DisplayName,
                    defaultNames = new[] { ep.DisplayName },
                    nicknames = new[] { ep.DisplayName }
                },
                ["willReportState"] = true,
                ["deviceInfo"] = new
                {
                    manufacturer = ep.Manufacturer,
                    model = ep.Model,
                    hwVersion = "1.0",
                    swVersion = ep.FirmwareVersion ?? "1.0.0"
                }
            };

            if (!string.IsNullOrWhiteSpace(ep.RoomHint))
            {
                item["roomHint"] = ep.RoomHint;
            }

            if (attributes.Count > 0)
            {
                item["attributes"] = attributes;
            }

            return item;
        }).ToList();

        return new
        {
            requestId,
            payload = new
            {
                agentUserId = principal.ExternalAgentUserId,
                devices = googleDevices
            }
        };
    }

    private async Task<object> HandleQueryAsync(
        string requestId,
        SmartHomeAuthenticatedPrincipal principal,
        JsonElement input,
        CancellationToken cancellationToken)
    {
        var requestedIds = new List<string>();
        if (input.TryGetProperty("payload", out var payload) &&
            payload.TryGetProperty("devices", out var devicesArr) &&
            devicesArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var dev in devicesArr.EnumerateArray())
            {
                if (dev.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                {
                    string? id = idProp.GetString();
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        requestedIds.Add(id);
                    }
                }
            }
        }

        var states = await _platformService.QueryStatesAsync(principal.TenantId, requestedIds, cancellationToken);
        var responseDevices = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        foreach (var id in requestedIds)
        {
            if (!states.TryGetValue(id, out var st))
            {
                responseDevices[id] = new
                {
                    status = "ERROR",
                    errorCode = "deviceNotFound",
                    online = false
                };
                continue;
            }

            var entry = new Dictionary<string, object?>
            {
                ["status"] = "SUCCESS",
                ["online"] = st.IsOnline
            };

            if (st.IsOn.HasValue)
            {
                entry["on"] = st.IsOn.Value;
            }

            if (st.TemperatureCelsius.HasValue)
            {
                entry["temperatureAmbientCelsius"] = st.TemperatureCelsius.Value;
            }

            responseDevices[id] = entry;
        }

        return new
        {
            requestId,
            payload = new
            {
                devices = responseDevices
            }
        };
    }

    private async Task<object> HandleExecuteAsync(
        string requestId,
        SmartHomeAuthenticatedPrincipal principal,
        JsonElement inputs,
        CancellationToken cancellationToken)
    {
        var requests = new List<SmartHomeCommandRequest>();

        foreach (var input in inputs.EnumerateArray())
        {
            if (!input.TryGetProperty("payload", out var payload) ||
                !payload.TryGetProperty("commands", out var commandsArr) ||
                commandsArr.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var cmdGroup in commandsArr.EnumerateArray())
            {
                if (!cmdGroup.TryGetProperty("devices", out var devArr) || devArr.ValueKind != JsonValueKind.Array ||
                    !cmdGroup.TryGetProperty("execution", out var execArr) || execArr.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var targetIds = new List<string>();
                foreach (var d in devArr.EnumerateArray())
                {
                    if (d.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(idProp.GetString()))
                    {
                        targetIds.Add(idProp.GetString()!);
                    }
                }

                foreach (var exec in execArr.EnumerateArray())
                {
                    string execCmd = exec.TryGetProperty("command", out var cp) && cp.ValueKind == JsonValueKind.String
                        ? cp.GetString() ?? string.Empty
                        : string.Empty;

                    if (string.Equals(execCmd, "action.devices.commands.OnOff", StringComparison.Ordinal))
                    {
                        bool? targetOn = null;
                        if (exec.TryGetProperty("params", out var prm) &&
                            prm.TryGetProperty("on", out var onProp) &&
                            (onProp.ValueKind == JsonValueKind.True || onProp.ValueKind == JsonValueKind.False))
                        {
                            targetOn = onProp.GetBoolean();
                        }

                        foreach (var targetId in targetIds)
                        {
                            requests.Add(new SmartHomeCommandRequest(targetId, "OnOff", targetOn, requestId));
                        }
                    }
                    else
                    {
                        foreach (var targetId in targetIds)
                        {
                            requests.Add(new SmartHomeCommandRequest(targetId, execCmd, null, requestId));
                        }
                    }
                }
            }
        }

        var outcomes = await _platformService.ExecuteCommandsAsync(
            principal.TenantId,
            $"GoogleHome:{principal.Username}",
            requests,
            cancellationToken);

        var commandResults = outcomes.Select<SmartHomeCommandOutcome, object>(o =>
        {
            if (o.Status == SmartHomeCommandOutcomeStatus.Success)
            {
                return new
                {
                    ids = new[] { o.EndpointId },
                    status = "SUCCESS",
                    states = new
                    {
                        online = true,
                        on = o.UpdatedState?.IsOn ?? false
                    }
                };
            }

            if (o.Status == SmartHomeCommandOutcomeStatus.DeviceOffline)
            {
                return new
                {
                    ids = new[] { o.EndpointId },
                    status = "OFFLINE",
                    states = new { online = false }
                };
            }

            return new
            {
                ids = new[] { o.EndpointId },
                status = "ERROR",
                errorCode = o.ErrorCode ?? "hardError"
            };
        }).ToList();

        return new
        {
            requestId,
            payload = new
            {
                commands = commandResults
            }
        };
    }

    private async Task<object> HandleDisconnectAsync(
        SmartHomeAuthenticatedPrincipal principal,
        CancellationToken cancellationToken)
    {
        await _oauthService.DisconnectProviderAsync(
            principal.TenantId,
            principal.UserId,
            SmartHomeProvider.GoogleHome,
            cancellationToken);
        return new { };
    }

    private static string MapGoogleDeviceType(SmartHomeApplianceKind kind) => kind switch
    {
        SmartHomeApplianceKind.Light => "action.devices.types.LIGHT",
        SmartHomeApplianceKind.Outlet => "action.devices.types.OUTLET",
        SmartHomeApplianceKind.Fan => "action.devices.types.FAN",
        SmartHomeApplianceKind.Heater => "action.devices.types.HEATER",
        SmartHomeApplianceKind.AirConditioner => "action.devices.types.AC_UNIT",
        SmartHomeApplianceKind.Curtain => "action.devices.types.CURTAIN",
        SmartHomeApplianceKind.Television => "action.devices.types.TV",
        SmartHomeApplianceKind.Sensor => "action.devices.types.SENSOR",
        _ => "action.devices.types.SWITCH"
    };
}
