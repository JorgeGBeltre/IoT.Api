using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using IoT.Application.Common.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace IoT.Api.Controllers.Integrations;

[ApiController]
public sealed class SmartHomeOAuthController : ControllerBase
{
    private readonly ISmartHomeOAuthService _oauthService;
    private readonly ISmartHomePlatformService _platformService;
    private readonly ITenantContext _tenantContext;
    private readonly IConfiguration _configuration;

    public SmartHomeOAuthController(
        ISmartHomeOAuthService oauthService,
        ISmartHomePlatformService platformService,
        ITenantContext tenantContext,
        IConfiguration configuration)
    {
        _oauthService = oauthService;
        _platformService = platformService;
        _tenantContext = tenantContext;
        _configuration = configuration;
    }

    /// <summary>
    /// Punto de entrada OAuth 2.0 Authorization Code para Google Home, Amazon Alexa y SmartThings.
    /// Valida estrictamente <c>client_id</c> y <c>redirect_uri</c> antes de redirigir a la pantalla de consentimiento.
    /// </summary>
    [HttpGet("integrations/oauth/authorize")]
    [HttpGet("integrations/google/oauth/authorize")]
    [HttpGet("integrations/alexa/oauth/authorize")]
    [AllowAnonymous]
    public IActionResult Authorize(
        [FromQuery(Name = "client_id")] string? clientId,
        [FromQuery(Name = "redirect_uri")] string? redirectUri,
        [FromQuery(Name = "response_type")] string? responseType,
        [FromQuery(Name = "state")] string? state,
        [FromQuery(Name = "scope")] string? scope = null,
        [FromQuery(Name = "code_challenge")] string? codeChallenge = null,
        [FromQuery(Name = "code_challenge_method")] string? codeChallengeMethod = null)
    {
        var validation = _oauthService.ValidateAuthorizeRequest(
            clientId,
            redirectUri,
            responseType,
            state,
            codeChallenge,
            codeChallengeMethod);

        if (validation.IsFailure)
        {
            return BadRequest(new
            {
                error = validation.Error.Code,
                error_description = validation.Error.Message
            });
        }

        string consentBase = ResolveFrontendConsentBaseUrl();
        string query = Request.QueryString.HasValue ? Request.QueryString.Value! : string.Empty;
        return Redirect($"{consentBase}/oauth/consent{query}");
    }

    public sealed record OAuthTokenFormOrJsonDto(
        [property: JsonPropertyName("grant_type")] string? GrantType,
        [property: JsonPropertyName("client_id")] string? ClientId,
        [property: JsonPropertyName("client_secret")] string? ClientSecret,
        [property: JsonPropertyName("code")] string? Code,
        [property: JsonPropertyName("redirect_uri")] string? RedirectUri,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("code_verifier")] string? CodeVerifier);

    /// <summary>
    /// Endpoint OAuth 2.0 Token Exchange (<c>authorization_code</c> y <c>refresh_token</c>).
    /// Soporta credenciales de cliente por HTTP Basic Auth, <c>application/x-www-form-urlencoded</c> o JSON.
    /// </summary>
    [HttpPost("integrations/oauth/token")]
    [HttpPost("integrations/google/oauth/token")]
    [HttpPost("integrations/alexa/oauth/token")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthRateLimit")]
    public async Task<IActionResult> ExchangeToken(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";

        string? grantType = null;
        string? clientId = null;
        string? clientSecret = null;
        string? code = null;
        string? redirectUri = null;
        string? refreshToken = null;
        string? codeVerifier = null;

        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(cancellationToken);
            grantType = form["grant_type"].ToString();
            clientId = form["client_id"].ToString();
            clientSecret = form["client_secret"].ToString();
            code = form["code"].ToString();
            redirectUri = form["redirect_uri"].ToString();
            refreshToken = form["refresh_token"].ToString();
            codeVerifier = form["code_verifier"].ToString();
        }
        else if (Request.ContentLength is > 0)
        {
            var body = await Request.ReadFromJsonAsync<OAuthTokenFormOrJsonDto>(cancellationToken: cancellationToken);
            if (body is not null)
            {
                grantType = body.GrantType;
                clientId = body.ClientId;
                clientSecret = body.ClientSecret;
                code = body.Code;
                redirectUri = body.RedirectUri;
                refreshToken = body.RefreshToken;
                codeVerifier = body.CodeVerifier;
            }
        }

        if (TryExtractBasicClientCredentials(Request, out var basicClientId, out var basicClientSecret))
        {
            if (string.IsNullOrWhiteSpace(clientId)) clientId = basicClientId;
            if (string.IsNullOrWhiteSpace(clientSecret)) clientSecret = basicClientSecret;
        }

        var result = await _oauthService.ExchangeTokenAsync(
            new SmartHomeTokenExchangeRequest(
                GrantType: grantType ?? string.Empty,
                ClientId: clientId ?? string.Empty,
                ClientSecret: clientSecret ?? string.Empty,
                Code: code,
                RedirectUri: redirectUri,
                RefreshToken: refreshToken,
                CodeVerifier: codeVerifier),
            cancellationToken);

        if (result.IsFailure)
        {
            int status = result.Error.Code == "invalid_client"
                ? StatusCodes.Status401Unauthorized
                : StatusCodes.Status400BadRequest;

            return StatusCode(status, new
            {
                error = result.Error.Code,
                error_description = result.Error.Message
            });
        }

        return Ok(new
        {
            access_token = result.Value.AccessToken,
            token_type = result.Value.TokenType,
            expires_in = result.Value.ExpiresInSeconds,
            refresh_token = result.Value.RefreshToken
        });
    }

    [HttpGet("api/v1/integrations/smart-home/oauth-context")]
    [Authorize]
    public async Task<IActionResult> GetConsentContext(
        [FromQuery(Name = "client_id")] string? clientId,
        [FromQuery(Name = "redirect_uri")] string? redirectUri,
        [FromQuery(Name = "response_type")] string? responseType,
        [FromQuery(Name = "state")] string? state,
        [FromQuery(Name = "code_challenge")] string? codeChallenge = null,
        [FromQuery(Name = "code_challenge_method")] string? codeChallengeMethod = null,
        CancellationToken cancellationToken = default)
    {
        if (_tenantContext.TenantId == Guid.Empty)
        {
            return Unauthorized();
        }

        var validation = _oauthService.ValidateAuthorizeRequest(
            clientId,
            redirectUri,
            responseType,
            state,
            codeChallenge,
            codeChallengeMethod);

        if (validation.IsFailure)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Solicitud OAuth inválida",
                Detail = validation.Error.Message,
                Status = StatusCodes.Status400BadRequest
            });
        }

        var endpoints = await _platformService.DiscoverEndpointsAsync(_tenantContext.TenantId, cancellationToken);
        return Ok(new
        {
            clientId = validation.Value.ClientId,
            provider = validation.Value.Provider.ToString(),
            providerDisplayName = validation.Value.ProviderDisplayName,
            redirectUri = validation.Value.RedirectUri,
            tenantId = _tenantContext.TenantId,
            eligibleEndpointCount = endpoints.Count,
            endpoints = endpoints.Take(12).Select(e => new
            {
                e.EndpointId,
                e.DisplayName,
                e.RoomHint,
                applianceKind = e.ApplianceKind.ToString()
            })
        });
    }

    public sealed record ApproveOAuthConsentDto(
        string ClientId,
        string RedirectUri,
        string State,
        bool Approved = true,
        string? Scope = null,
        string? CodeChallenge = null,
        string? CodeChallengeMethod = null);

    [HttpPost("api/v1/integrations/smart-home/oauth-approve")]
    [Authorize]
    public async Task<IActionResult> ApproveConsent(
        [FromBody] ApproveOAuthConsentDto request,
        CancellationToken cancellationToken)
    {
        var sub = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        if (!Guid.TryParse(sub, out var userId) || _tenantContext.TenantId == Guid.Empty)
        {
            return Unauthorized();
        }

        var validation = _oauthService.ValidateAuthorizeRequest(
            request.ClientId,
            request.RedirectUri,
            "code",
            request.State,
            request.CodeChallenge,
            request.CodeChallengeMethod);

        if (validation.IsFailure)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Solicitud OAuth inválida",
                Detail = validation.Error.Message,
                Status = StatusCodes.Status400BadRequest
            });
        }

        if (!request.Approved)
        {
            string sep = validation.Value.RedirectUri.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            string deniedUrl =
                $"{validation.Value.RedirectUri}{sep}error=access_denied&state={Uri.EscapeDataString(request.State.Trim())}";
            return Ok(new { redirectUrl = deniedUrl });
        }

        var approved = await _oauthService.ApproveAuthorizationAsync(
            _tenantContext.TenantId,
            userId,
            _tenantContext.CustomerId,
            request.ClientId,
            request.RedirectUri,
            request.Scope,
            request.State,
            request.CodeChallenge,
            request.CodeChallengeMethod,
            cancellationToken);

        if (approved.IsFailure)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "No se pudo autorizar la vinculación",
                Detail = approved.Error.Message,
                Status = StatusCodes.Status400BadRequest
            });
        }

        return Ok(new { redirectUrl = approved.Value });
    }

    [HttpGet("api/v1/integrations/smart-home/links")]
    [Authorize]
    public async Task<IActionResult> ListAccountLinks(CancellationToken cancellationToken)
    {
        var sub = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        if (!Guid.TryParse(sub, out var userId) || _tenantContext.TenantId == Guid.Empty)
        {
            return Unauthorized();
        }

        var links = await _oauthService.ListAccountLinksAsync(_tenantContext.TenantId, userId, cancellationToken);
        var endpoints = await _platformService.DiscoverEndpointsAsync(_tenantContext.TenantId, cancellationToken);

        return Ok(new
        {
            links,
            eligibleEndpointCount = endpoints.Count,
            eligibleEndpoints = endpoints.Select(e => new
            {
                e.EndpointId,
                e.DeviceId,
                e.Channel,
                e.DisplayName,
                e.RoomHint,
                applianceKind = e.ApplianceKind.ToString(),
                traits = e.Traits.Select(t => t.ToString()).ToArray()
            })
        });
    }

    [HttpDelete("api/v1/integrations/smart-home/links/{linkId:guid}")]
    [Authorize]
    public async Task<IActionResult> RevokeAccountLink([FromRoute] Guid linkId, CancellationToken cancellationToken)
    {
        var sub = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        if (!Guid.TryParse(sub, out var userId) || _tenantContext.TenantId == Guid.Empty)
        {
            return Unauthorized();
        }

        bool isAdmin = User.IsInRole("Admin") || User.IsInRole("SuperAdmin");
        var res = await _oauthService.RevokeAccountLinkAsync(_tenantContext.TenantId, userId, linkId, isAdmin, cancellationToken);
        if (res.IsFailure)
        {
            return NotFound(new ProblemDetails
            {
                Title = "Vínculo no encontrado",
                Detail = res.Error.Message,
                Status = StatusCodes.Status404NotFound
            });
        }

        return Ok(new { success = true });
    }

    private string ResolveFrontendConsentBaseUrl()
    {
        string? explicitBase = _configuration["SmartHome:ConsentUiBaseUrl"]?.Trim();
        if (!string.IsNullOrWhiteSpace(explicitBase))
        {
            return explicitBase.TrimEnd('/');
        }

        var cors = _configuration.GetSection("Cors:AllowedOrigins").Get<string[]>();
        string? firstOrigin = cors?.FirstOrDefault(o => !string.IsNullOrWhiteSpace(o))?.Trim();
        if (!string.IsNullOrWhiteSpace(firstOrigin))
        {
            return firstOrigin.TrimEnd('/');
        }

        return string.Empty;
    }

    private static bool TryExtractBasicClientCredentials(HttpRequest request, out string clientId, out string clientSecret)
    {
        clientId = string.Empty;
        clientSecret = string.Empty;

        if (!request.Headers.TryGetValue("Authorization", out var headerValues))
        {
            return false;
        }

        string raw = headerValues.ToString().Trim();
        if (!raw.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            byte[] decoded = Convert.FromBase64String(raw["Basic ".Length..].Trim());
            string pair = Encoding.UTF8.GetString(decoded);
            int colon = pair.IndexOf(':');
            if (colon <= 0)
            {
                return false;
            }

            clientId = Uri.UnescapeDataString(pair[..colon]);
            clientSecret = Uri.UnescapeDataString(pair[(colon + 1)..]);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
