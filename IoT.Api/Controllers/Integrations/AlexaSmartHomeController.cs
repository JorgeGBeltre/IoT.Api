using System.Text.Json;
using IoT.Application.Common.Interfaces;
using IoT.Domain.Entities;
using IoT.Domain.Repositories;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IoT.Api.Controllers.Integrations;

/// <summary>
/// Adaptador oficial Amazon Alexa Smart Home Skill API v3 (<c>Alexa.Discovery</c>, <c>Alexa.Authorization</c>,
/// <c>Alexa.PowerController</c>, <c>Alexa.ReportState</c>, <c>Alexa.TemperatureSensor</c>, <c>Alexa.RangeController</c>).
/// </summary>
[ApiController]
[Route("integrations/alexa")]
public sealed class AlexaSmartHomeController : ControllerBase
{
    private readonly ISmartHomeOAuthService _oauthService;
    private readonly ISmartHomePlatformService _platformService;
    private readonly ITenantContext _tenantContext;
    private readonly ICustomerRepository _customerRepository;

    public AlexaSmartHomeController(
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

    [HttpPost("smart-home")]
    [AllowAnonymous]
    public async Task<IActionResult> HandleDirective([FromBody] JsonElement root, CancellationToken cancellationToken)
    {
        if (!root.TryGetProperty("directive", out var directive) || directive.ValueKind != JsonValueKind.Object)
        {
            return BadRequest(BuildAlexaErrorResponse(null, null, "INVALID_DIRECTIVE", "Missing directive envelope."));
        }

        var header = directive.TryGetProperty("header", out var hdr) ? hdr : default;
        string ns = header.ValueKind == JsonValueKind.Object && header.TryGetProperty("namespace", out var nsp)
            ? nsp.GetString() ?? string.Empty
            : string.Empty;
        string name = header.ValueKind == JsonValueKind.Object && header.TryGetProperty("name", out var nmp)
            ? nmp.GetString() ?? string.Empty
            : string.Empty;
        string? correlationToken = header.ValueKind == JsonValueKind.Object && header.TryGetProperty("correlationToken", out var ctp)
            ? ctp.GetString()
            : null;
        string? endpointId = directive.TryGetProperty("endpoint", out var epObj) &&
                             epObj.ValueKind == JsonValueKind.Object &&
                             epObj.TryGetProperty("endpointId", out var eid)
            ? eid.GetString()
            : null;

        string? rawToken = ExtractAlexaToken(directive) ?? SmartHomeRequestAuthenticator.ExtractBearerHeader(Request);
        var principal = await SmartHomeRequestAuthenticator.AuthenticateAndBindTenantAsync(
            rawToken,
            SmartHomeProvider.Alexa,
            _oauthService,
            _tenantContext,
            _customerRepository,
            cancellationToken);

        if (principal is null)
        {
            return Ok(BuildAlexaErrorResponse(
                correlationToken,
                endpointId,
                "INVALID_AUTHORIZATION_CREDENTIAL",
                "The OAuth 2.0 access token is invalid, expired, or revoked."));
        }

        if (ns == "Alexa.Authorization" && name == "AcceptGrant")
        {
            return Ok(await HandleAcceptGrantAsync(principal, directive, cancellationToken));
        }

        if (ns == "Alexa.Discovery" && name == "Discover")
        {
            return Ok(await HandleDiscoverAsync(principal, cancellationToken));
        }

        if (ns == "Alexa" && name == "ReportState")
        {
            return Ok(await HandleReportStateAsync(principal, endpointId, correlationToken, cancellationToken));
        }

        if (ns == "Alexa.PowerController" && (name == "TurnOn" || name == "TurnOff"))
        {
            bool targetOn = name == "TurnOn";
            return Ok(await HandlePowerCommandAsync(principal, endpointId, targetOn, correlationToken, cancellationToken));
        }

        return Ok(BuildAlexaErrorResponse(
            correlationToken,
            endpointId,
            "INVALID_DIRECTIVE",
            $"Unsupported directive {ns}.{name}."));
    }

    private async Task<object> HandleAcceptGrantAsync(
        SmartHomeAuthenticatedPrincipal principal,
        JsonElement directive,
        CancellationToken cancellationToken)
    {
        string? grantCode = null;
        if (directive.TryGetProperty("payload", out var payload) &&
            payload.TryGetProperty("grant", out var grant) &&
            grant.TryGetProperty("code", out var codeProp))
        {
            grantCode = codeProp.GetString();
        }

        if (!string.IsNullOrWhiteSpace(grantCode))
        {
            await _oauthService.StoreAlexaProactiveGrantAsync(principal.AccountLinkId, grantCode!, cancellationToken);
        }

        return new
        {
            @event = new
            {
                header = new
                {
                    @namespace = "Alexa.Authorization",
                    name = "AcceptGrant.Response",
                    payloadVersion = "3",
                    messageId = Guid.NewGuid().ToString("D")
                },
                payload = new { }
            }
        };
    }

    private async Task<object> HandleDiscoverAsync(
        SmartHomeAuthenticatedPrincipal principal,
        CancellationToken cancellationToken)
    {
        var endpoints = await _platformService.DiscoverEndpointsAsync(principal.TenantId, cancellationToken);
        var alexaEndpoints = endpoints.Select(ep =>
        {
            var capabilities = new List<object>
            {
                new
                {
                    type = "AlexaInterface",
                    @interface = "Alexa",
                    version = "3"
                },
                new
                {
                    type = "AlexaInterface",
                    @interface = "Alexa.EndpointHealth",
                    version = "3",
                    properties = new
                    {
                        supported = new[] { new { name = "connectivity" } },
                        proactivelyReported = true,
                        retrievable = true
                    }
                }
            };

            if (ep.Traits.Contains(SmartHomeTrait.OnOff))
            {
                capabilities.Add(new
                {
                    type = "AlexaInterface",
                    @interface = "Alexa.PowerController",
                    version = "3",
                    properties = new
                    {
                        supported = new[] { new { name = "powerState" } },
                        proactivelyReported = true,
                        retrievable = true
                    }
                });
            }

            if (ep.Traits.Contains(SmartHomeTrait.TemperatureSensor))
            {
                capabilities.Add(new
                {
                    type = "AlexaInterface",
                    @interface = "Alexa.TemperatureSensor",
                    version = "3",
                    properties = new
                    {
                        supported = new[] { new { name = "temperature" } },
                        proactivelyReported = false,
                        retrievable = true
                    }
                });
            }

            if (ep.Traits.Contains(SmartHomeTrait.LevelSensor))
            {
                capabilities.Add(new
                {
                    type = "AlexaInterface",
                    @interface = "Alexa.RangeController",
                    instance = "Tank.Level",
                    version = "3",
                    properties = new
                    {
                        supported = new[] { new { name = "rangeValue" } },
                        proactivelyReported = false,
                        retrievable = true,
                        nonControllable = true
                    },
                    capabilityResources = new
                    {
                        friendlyNames = new object[]
                        {
                            new { @type = "text", value = new { text = "Nivel", locale = "es-ES" } },
                            new { @type = "text", value = new { text = "Level", locale = "en-US" } }
                        }
                    },
                    configuration = new
                    {
                        supportedRange = new { minimumValue = 0, maximumValue = 100, precision = 1 },
                        unitOfMeasure = "Alexa.Unit.Percent"
                    }
                });
            }

            string description = string.IsNullOrWhiteSpace(ep.RoomHint)
                ? $"{ep.Manufacturer} {ep.Model}"
                : $"{ep.DisplayName} ({ep.RoomHint})";

            return new
            {
                endpointId = ep.EndpointId,
                manufacturerName = ep.Manufacturer,
                friendlyName = ep.DisplayName,
                description,
                displayCategories = new[] { MapAlexaDisplayCategory(ep.ApplianceKind) },
                capabilities
            };
        }).ToList();

        return new
        {
            @event = new
            {
                header = new
                {
                    @namespace = "Alexa.Discovery",
                    name = "Discover.Response",
                    payloadVersion = "3",
                    messageId = Guid.NewGuid().ToString("D")
                },
                payload = new
                {
                    endpoints = alexaEndpoints
                }
            }
        };
    }

    private async Task<object> HandleReportStateAsync(
        SmartHomeAuthenticatedPrincipal principal,
        string? endpointId,
        string? correlationToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
        {
            return BuildAlexaErrorResponse(correlationToken, endpointId, "NO_SUCH_ENDPOINT", "Missing endpointId.");
        }

        var states = await _platformService.QueryStatesAsync(principal.TenantId, new[] { endpointId }, cancellationToken);
        if (!states.TryGetValue(endpointId, out var st))
        {
            return BuildAlexaErrorResponse(correlationToken, endpointId, "NO_SUCH_ENDPOINT", "Endpoint not found.");
        }

        string nowIso = DateTime.UtcNow.ToString("O");
        var properties = BuildAlexaStateProperties(st, nowIso);

        return new
        {
            context = new { properties },
            @event = new
            {
                header = BuildAlexaHeader("Alexa", "StateReport", correlationToken),
                endpoint = new { endpointId },
                payload = new { }
            }
        };
    }

    private async Task<object> HandlePowerCommandAsync(
        SmartHomeAuthenticatedPrincipal principal,
        string? endpointId,
        bool targetOn,
        string? correlationToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
        {
            return BuildAlexaErrorResponse(correlationToken, endpointId, "NO_SUCH_ENDPOINT", "Missing endpointId.");
        }

        var outcomes = await _platformService.ExecuteCommandsAsync(
            principal.TenantId,
            $"Alexa:{principal.Username}",
            new[] { new SmartHomeCommandRequest(endpointId, "OnOff", targetOn, correlationToken) },
            cancellationToken);

        var outcome = outcomes[0];
        if (outcome.Status == SmartHomeCommandOutcomeStatus.DeviceNotFound)
        {
            return BuildAlexaErrorResponse(correlationToken, endpointId, "NO_SUCH_ENDPOINT", "Device not found.");
        }

        if (outcome.Status == SmartHomeCommandOutcomeStatus.DeviceOffline)
        {
            return BuildAlexaErrorResponse(correlationToken, endpointId, "BRIDGE_UNREACHABLE", "Device is currently offline.");
        }

        if (outcome.Status != SmartHomeCommandOutcomeStatus.Success)
        {
            return BuildAlexaErrorResponse(correlationToken, endpointId, "INVALID_DIRECTIVE", "Operation not supported on this device.");
        }

        string nowIso = DateTime.UtcNow.ToString("O");
        var properties = outcome.UpdatedState is not null
            ? BuildAlexaStateProperties(outcome.UpdatedState, nowIso)
            : new List<object>
            {
                new
                {
                    @namespace = "Alexa.PowerController",
                    name = "powerState",
                    value = targetOn ? "ON" : "OFF",
                    timeOfSample = nowIso,
                    uncertaintyInMilliseconds = 200
                }
            };

        return new
        {
            context = new { properties },
            @event = new
            {
                header = BuildAlexaHeader("Alexa", "Response", correlationToken),
                endpoint = new { endpointId },
                payload = new { }
            }
        };
    }

    private static List<object> BuildAlexaStateProperties(SmartHomeEndpointState st, string nowIso)
    {
        var props = new List<object>
        {
            new
            {
                @namespace = "Alexa.EndpointHealth",
                name = "connectivity",
                value = new { value = st.IsOnline ? "OK" : "UNREACHABLE" },
                timeOfSample = nowIso,
                uncertaintyInMilliseconds = 200
            }
        };

        if (st.IsOn.HasValue)
        {
            props.Add(new
            {
                @namespace = "Alexa.PowerController",
                name = "powerState",
                value = st.IsOn.Value ? "ON" : "OFF",
                timeOfSample = nowIso,
                uncertaintyInMilliseconds = 200
            });
        }

        if (st.TemperatureCelsius.HasValue)
        {
            props.Add(new
            {
                @namespace = "Alexa.TemperatureSensor",
                name = "temperature",
                value = new { value = st.TemperatureCelsius.Value, scale = "CELSIUS" },
                timeOfSample = nowIso,
                uncertaintyInMilliseconds = 500
            });
        }

        if (st.LevelPercent.HasValue)
        {
            props.Add(new
            {
                @namespace = "Alexa.RangeController",
                instance = "Tank.Level",
                name = "rangeValue",
                value = st.LevelPercent.Value,
                timeOfSample = nowIso,
                uncertaintyInMilliseconds = 500
            });
        }

        return props;
    }

    private static string? ExtractAlexaToken(JsonElement directive)
    {
        if (directive.TryGetProperty("endpoint", out var ep) &&
            ep.ValueKind == JsonValueKind.Object &&
            ep.TryGetProperty("scope", out var epScope) &&
            epScope.TryGetProperty("token", out var epTok) &&
            epTok.ValueKind == JsonValueKind.String)
        {
            return epTok.GetString();
        }

        if (directive.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object)
        {
            if (payload.TryGetProperty("scope", out var pScope) &&
                pScope.TryGetProperty("token", out var pTok) &&
                pTok.ValueKind == JsonValueKind.String)
            {
                return pTok.GetString();
            }

            if (payload.TryGetProperty("grantee", out var grantee) &&
                grantee.TryGetProperty("token", out var gTok) &&
                gTok.ValueKind == JsonValueKind.String)
            {
                return gTok.GetString();
            }
        }

        return null;
    }

    private static object BuildAlexaHeader(string ns, string name, string? correlationToken)
    {
        if (!string.IsNullOrWhiteSpace(correlationToken))
        {
            return new
            {
                @namespace = ns,
                name,
                payloadVersion = "3",
                messageId = Guid.NewGuid().ToString("D"),
                correlationToken
            };
        }

        return new
        {
            @namespace = ns,
            name,
            payloadVersion = "3",
            messageId = Guid.NewGuid().ToString("D")
        };
    }

    private static object BuildAlexaErrorResponse(
        string? correlationToken,
        string? endpointId,
        string errorType,
        string message)
    {
        return new
        {
            @event = new
            {
                header = BuildAlexaHeader("Alexa", "ErrorResponse", correlationToken),
                endpoint = string.IsNullOrWhiteSpace(endpointId) ? null : new { endpointId },
                payload = new
                {
                    type = errorType,
                    message
                }
            }
        };
    }

    private static string MapAlexaDisplayCategory(SmartHomeApplianceKind kind) => kind switch
    {
        SmartHomeApplianceKind.Light => "LIGHT",
        SmartHomeApplianceKind.Outlet => "SMARTPLUG",
        SmartHomeApplianceKind.Fan => "FAN",
        SmartHomeApplianceKind.Heater => "SPACE_HEATER",
        SmartHomeApplianceKind.AirConditioner => "AIR_CONDITIONER",
        SmartHomeApplianceKind.Curtain => "INTERIOR_BLIND",
        SmartHomeApplianceKind.Television => "TV",
        SmartHomeApplianceKind.Sensor => "TEMPERATURE_SENSOR",
        _ => "SWITCH"
    };
}
