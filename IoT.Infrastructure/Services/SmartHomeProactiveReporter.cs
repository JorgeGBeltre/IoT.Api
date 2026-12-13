using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IoT.Application.Common.Interfaces;
using IoT.Application.SmartHome;
using IoT.Domain.Entities;
using IoT.Domain.Repositories;
using IoT.Infrastructure.Persistence;
using IoT.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace IoT.Infrastructure.Services;

/// <summary>
/// Despacha notificaciones proactivas de cambio de estado (<c>Report State</c> a Google HomeGraph,
/// <c>ChangeReport</c> a Amazon Alexa Event Gateway v3 y <c>stateCallback</c> a SmartThings) únicamente
/// cuando ocurren deltas reales de estado y respetando el aislamiento por subárbol <c>Customer</c>.
/// </summary>
public sealed class SmartHomeProactiveReporter : ISmartHomeStateReporter
{
    private readonly ApplicationDbContext _dbContext;
    private readonly ISmartHomeRepository _smartHomeRepository;
    private readonly IStateCacheService _stateCache;
    private readonly ITenantContext? _tenantContext;
    private readonly IConfiguration _configuration;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly ILogger<SmartHomeProactiveReporter> _logger;

    private string? _cachedGoogleAccessToken;
    private DateTime _cachedGoogleTokenExpiresUtc = DateTime.MinValue;
    private readonly SemaphoreSlim _googleTokenLock = new(1, 1);

    public SmartHomeProactiveReporter(
        ApplicationDbContext dbContext,
        ISmartHomeRepository smartHomeRepository,
        IStateCacheService stateCache,
        IConfiguration configuration,
        ILogger<SmartHomeProactiveReporter> logger,
        ITenantContext? tenantContext = null,
        IHttpClientFactory? httpClientFactory = null)
    {
        _dbContext = dbContext;
        _smartHomeRepository = smartHomeRepository;
        _stateCache = stateCache;
        _configuration = configuration;
        _logger = logger;
        _tenantContext = tenantContext;
        _httpClientFactory = httpClientFactory;
    }

    public async Task ReportStateDeltaAsync(
        Guid tenantId,
        Guid deviceId,
        IReadOnlyDictionary<string, double> deltaMetrics,
        bool isOnline,
        string causeType,
        CancellationToken cancellationToken = default)
    {
        if (_httpClientFactory is null || deltaMetrics.Count == 0)
        {
            return;
        }

        using var _ = TenantContextExtensions.BeginSystemOperationIfPresent(_tenantContext);

        var links = await _smartHomeRepository.ListActiveLinksByTenantSystemAsync(tenantId, cancellationToken);
        if (links.Count == 0)
        {
            return;
        }

        var device = await _dbContext.Devices
            .IgnoreQueryFilters()
            .Include(d => d.Capabilities)
            .FirstOrDefaultAsync(d => d.TenantId == tenantId && d.Id == deviceId, cancellationToken);
        if (device is null)
        {
            return;
        }

        var attrs = await _dbContext.DeviceAttributes
            .IgnoreQueryFilters()
            .Where(a => a.TenantId == tenantId && a.DeviceId == deviceId)
            .ToListAsync(cancellationToken);

        var fullMetrics = await _stateCache.GetDeviceMetricsShadowAsync(tenantId, deviceId, cancellationToken)
            ?? deltaMetrics;

        var endpoints = SmartHomeEndpointMapper.ProjectDeviceEndpoints(device, attrs, fullMetrics);
        if (endpoints.Count == 0)
        {
            return;
        }

        var deviceCustomer = device.CustomerId.HasValue
            ? await _dbContext.Customers.IgnoreQueryFilters().FirstOrDefaultAsync(c => c.Id == device.CustomerId.Value, cancellationToken)
            : null;

        var customerIds = links.Select(l => l.CustomerId).Where(id => id != Guid.Empty).Distinct().ToArray();
        var linkCustomers = await _dbContext.Customers
            .IgnoreQueryFilters()
            .Where(c => customerIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.Path, cancellationToken);

        foreach (var link in links)
        {
            // Aislamiento de subárbol Customer: un vínculo acotado a una sucursal jamás recibe eventos de otra rama
            if (deviceCustomer is not null &&
                linkCustomers.TryGetValue(link.CustomerId, out var linkPath) &&
                !string.IsNullOrWhiteSpace(linkPath) &&
                !IsDescendantOrEqualLtree(deviceCustomer.Path, linkPath))
            {
                continue;
            }

            try
            {
                if (link.Provider == SmartHomeProvider.GoogleHome)
                {
                    await PushGoogleReportStateAsync(link, device, endpoints, fullMetrics, isOnline, cancellationToken);
                }
                else if (link.Provider == SmartHomeProvider.Alexa)
                {
                    await PushAlexaChangeReportsAsync(link, device, endpoints, fullMetrics, isOnline, causeType, cancellationToken);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Outbound SmartHome delta notification skipped/failed for link {LinkId}", link.Id);
            }
        }
    }

    public async Task RequestSyncForTenantAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        if (_httpClientFactory is null)
        {
            return;
        }

        using var _ = TenantContextExtensions.BeginSystemOperationIfPresent(_tenantContext);
        var links = await _smartHomeRepository.ListActiveLinksByTenantSystemAsync(tenantId, cancellationToken);
        var googleLinks = links.Where(l => l.Provider == SmartHomeProvider.GoogleHome).ToList();
        if (googleLinks.Count == 0)
        {
            return;
        }

        string? googleToken = await AcquireGoogleHomeGraphTokenAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(googleToken))
        {
            return;
        }

        var http = _httpClientFactory.CreateClient("SmartHomeCloudClient");
        foreach (var link in googleLinks)
        {
            try
            {
                using var req = new HttpRequestMessage(
                    HttpMethod.Post,
                    "https://homegraph.googleapis.com/v1/devices:requestSync");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", googleToken);
                req.Content = JsonContent.Create(new
                {
                    agentUserId = link.ExternalAgentUserId,
                    @async = true
                });
                using var _res = await http.SendAsync(req, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Google HomeGraph RequestSync failed for link {LinkId}", link.Id);
            }
        }
    }

    private async Task PushGoogleReportStateAsync(
        SmartHomeAccountLink link,
        Device device,
        IReadOnlyList<SmartHomeEndpointDescriptor> endpoints,
        IReadOnlyDictionary<string, double> metrics,
        bool isOnline,
        CancellationToken cancellationToken)
    {
        string? googleToken = await AcquireGoogleHomeGraphTokenAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(googleToken) || _httpClientFactory is null)
        {
            return;
        }

        var statesPayload = new Dictionary<string, object>();
        foreach (var ep in endpoints)
        {
            var st = SmartHomeEndpointMapper.BuildEndpointState(ep.EndpointId, device, ep.Channel, isOnline, metrics);
            var epState = new Dictionary<string, object?>
            {
                ["online"] = st.IsOnline
            };
            if (ep.Traits.Contains(SmartHomeTrait.OnOff))
            {
                epState["on"] = st.IsOn ?? false;
            }
            if (ep.Traits.Contains(SmartHomeTrait.TemperatureSensor) && st.TemperatureCelsius.HasValue)
            {
                epState["temperatureAmbientCelsius"] = st.TemperatureCelsius.Value;
            }
            statesPayload[ep.EndpointId] = epState;
        }

        var http = _httpClientFactory.CreateClient("SmartHomeCloudClient");
        using var req = new HttpRequestMessage(
            HttpMethod.Post,
            "https://homegraph.googleapis.com/v1/devices:reportStateAndNotification");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", googleToken);
        req.Content = JsonContent.Create(new
        {
            requestId = Guid.NewGuid().ToString("D"),
            agentUserId = link.ExternalAgentUserId,
            payload = new
            {
                devices = new
                {
                    states = statesPayload
                }
            }
        });

        using var _res = await http.SendAsync(req, cancellationToken);
    }

    private async Task PushAlexaChangeReportsAsync(
        SmartHomeAccountLink link,
        Device device,
        IReadOnlyList<SmartHomeEndpointDescriptor> endpoints,
        IReadOnlyDictionary<string, double> metrics,
        bool isOnline,
        string causeType,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(link.EventAccessTokenProtected) || _httpClientFactory is null)
        {
            return;
        }

        string master = _configuration["SmartHome:JwtSecretKey"] ?? _configuration["Jwt:SecretKey"] ?? string.Empty;
        if (master.Length < 16)
        {
            return;
        }

        string? bearerToken = SmartHomeTokenProtector.Unprotect(link.EventAccessTokenProtected, master, link.Id);
        if (string.IsNullOrWhiteSpace(bearerToken))
        {
            return;
        }

        string gatewayUrl = !string.IsNullOrWhiteSpace(link.EventEndpointUrl)
            ? link.EventEndpointUrl!
            : (_configuration["SmartHome:Alexa:EventGatewayUrl"] ?? "https://api.amazonalexa.com/v3/events");

        string alexaCause = causeType is "PHYSICAL_INTERACTION" or "VOICE_INTERACTION" or "APP_INTERACTION"
            ? causeType
            : "PHYSICAL_INTERACTION";

        var http = _httpClientFactory.CreateClient("SmartHomeCloudClient");
        string nowIso = DateTime.UtcNow.ToString("O");

        foreach (var ep in endpoints)
        {
            if (!ep.Traits.Contains(SmartHomeTrait.OnOff))
            {
                continue;
            }

            var st = SmartHomeEndpointMapper.BuildEndpointState(ep.EndpointId, device, ep.Channel, isOnline, metrics);
            using var req = new HttpRequestMessage(HttpMethod.Post, gatewayUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            req.Content = JsonContent.Create(new
            {
                @event = new
                {
                    header = new
                    {
                        @namespace = "Alexa",
                        name = "ChangeReport",
                        messageId = Guid.NewGuid().ToString("D"),
                        payloadVersion = "3"
                    },
                    endpoint = new
                    {
                        scope = new
                        {
                            type = "BearerToken",
                            token = bearerToken
                        },
                        endpointId = ep.EndpointId
                    },
                    payload = new
                    {
                        change = new
                        {
                            cause = new { type = alexaCause },
                            properties = new object[]
                            {
                                new
                                {
                                    @namespace = "Alexa.PowerController",
                                    name = "powerState",
                                    value = (st.IsOn ?? false) ? "ON" : "OFF",
                                    timeOfSample = nowIso,
                                    uncertaintyInMilliseconds = 200
                                }
                            }
                        }
                    }
                },
                context = new
                {
                    properties = new object[]
                    {
                        new
                        {
                            @namespace = "Alexa.EndpointHealth",
                            name = "connectivity",
                            value = new { value = isOnline ? "OK" : "UNREACHABLE" },
                            timeOfSample = nowIso,
                            uncertaintyInMilliseconds = 200
                        }
                    }
                }
            });

            using var _res = await http.SendAsync(req, cancellationToken);
        }
    }

    private async Task<string?> AcquireGoogleHomeGraphTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_cachedGoogleAccessToken) &&
            DateTime.UtcNow < _cachedGoogleTokenExpiresUtc)
        {
            return _cachedGoogleAccessToken;
        }

        string? jsonPath = _configuration["SmartHome:GoogleHome:ServiceAccountJsonPath"];
        string? inlineJson = _configuration["SmartHome:GoogleHome:ServiceAccountJson"];
        if (string.IsNullOrWhiteSpace(inlineJson) &&
            !string.IsNullOrWhiteSpace(jsonPath) &&
            File.Exists(jsonPath))
        {
            inlineJson = await File.ReadAllTextAsync(jsonPath, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(inlineJson) || _httpClientFactory is null)
        {
            return null;
        }

        await _googleTokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrWhiteSpace(_cachedGoogleAccessToken) &&
                DateTime.UtcNow < _cachedGoogleTokenExpiresUtc)
            {
                return _cachedGoogleAccessToken;
            }

            using var doc = JsonDocument.Parse(inlineJson);
            string? clientEmail = doc.RootElement.TryGetProperty("client_email", out var ce) ? ce.GetString() : null;
            string? privateKeyPem = doc.RootElement.TryGetProperty("private_key", out var pk) ? pk.GetString() : null;
            string tokenUri = (doc.RootElement.TryGetProperty("token_uri", out var tu) ? tu.GetString() : null)
                ?? "https://oauth2.googleapis.com/token";

            if (string.IsNullOrWhiteSpace(clientEmail) || string.IsNullOrWhiteSpace(privateKeyPem))
            {
                return null;
            }

            using var rsa = RSA.Create();
            rsa.ImportFromPem(privateKeyPem);
            var signingCredentials = new SigningCredentials(new RsaSecurityKey(rsa), SecurityAlgorithms.RsaSha256)
            {
                CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false }
            };

            var now = DateTime.UtcNow;
            var assertionDescriptor = new SecurityTokenDescriptor
            {
                Issuer = clientEmail,
                Audience = tokenUri,
                IssuedAt = now,
                NotBefore = now.AddSeconds(-10),
                Expires = now.AddMinutes(55),
                Subject = new ClaimsIdentity(new[]
                {
                    new Claim("scope", "https://www.googleapis.com/auth/homegraph")
                }),
                SigningCredentials = signingCredentials
            };

            string assertion = new JwtSecurityTokenHandler().WriteToken(
                new JwtSecurityTokenHandler().CreateToken(assertionDescriptor));

            var http = _httpClientFactory.CreateClient("SmartHomeCloudClient");
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = assertion
            });
            using var res = await http.PostAsync(tokenUri, form, cancellationToken);
            if (!res.IsSuccessStatusCode)
            {
                return null;
            }

            var tokenResp = await res.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
            string? accessToken = tokenResp.TryGetProperty("access_token", out var at) ? at.GetString() : null;
            int expiresIn = tokenResp.TryGetProperty("expires_in", out var ei) && ei.TryGetInt32(out int sec) ? sec : 3300;
            if (!string.IsNullOrWhiteSpace(accessToken))
            {
                _cachedGoogleAccessToken = accessToken;
                _cachedGoogleTokenExpiresUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn - 120));
                return _cachedGoogleAccessToken;
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to mint Google HomeGraph Service Account OAuth token.");
            return null;
        }
        finally
        {
            _googleTokenLock.Release();
        }
    }

    private static bool IsDescendantOrEqualLtree(string candidatePath, string ancestorPath)
    {
        if (string.Equals(candidatePath, ancestorPath, StringComparison.Ordinal))
        {
            return true;
        }

        return candidatePath.StartsWith(ancestorPath + ".", StringComparison.Ordinal);
    }
}
