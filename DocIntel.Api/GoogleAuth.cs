using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace DocIntel.Api;

public static class GoogleAuthDefaults
{
    public const string PolicyName = "GoogleUser";
    public const string Authority = "https://accounts.google.com";
    public const string MetadataAddress = "https://accounts.google.com/.well-known/openid-configuration";
}

/// <summary>
/// Configuration for validating Google Identity Services (OIDC) ID tokens.
/// </summary>
public sealed class GoogleAuthOptions
{
    public const string SectionName = "Authentication:Google";

    /// <summary>Google OAuth 2.0 Web Client ID (expected JWT <c>aud</c> claim).</summary>
    public string ClientId { get; set; } = string.Empty;

    /// <summary>Optional list of permitted Google Workspace hosted domains or verified email domains.</summary>
    public string[] AllowedDomains { get; set; } = [];

    /// <summary>Optional list of permitted Google account email addresses.</summary>
    public string[] AllowedEmails { get; set; } = [];

    /// <summary>When true, rejects tokens whose <c>email_verified</c> claim is not <c>true</c>.</summary>
    public bool RequireVerifiedEmail { get; set; } = true;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId);

    public IReadOnlyList<string> NormalizedAllowedDomains =>
        AllowedDomains
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Trim().TrimStart('@'))
            .ToArray();

    public IReadOnlyList<string> NormalizedAllowedEmails =>
        AllowedEmails
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.Trim())
            .ToArray();

    public bool HasAccessRestrictions =>
        NormalizedAllowedDomains.Count > 0 || NormalizedAllowedEmails.Count > 0;
}

/// <summary>
/// Verified Google user profile extracted from a validated ID token.
/// </summary>
public sealed record AuthenticatedUser(
    string UserId,
    string Email,
    bool EmailVerified,
    string Name,
    string? Picture,
    string? HostedDomain);

public static class ClaimsPrincipalExtensions
{
    public static AuthenticatedUser? GetAuthenticatedUser(this ClaimsPrincipal principal)
    {
        var userId = principal.FindFirstValue("sub")
            ?? principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
            return null;

        var email = principal.FindFirstValue("email")
            ?? principal.FindFirstValue(ClaimTypes.Email)
            ?? string.Empty;

        var emailVerifiedRaw = principal.FindFirstValue("email_verified");
        var emailVerified = string.Equals(emailVerifiedRaw, "true", StringComparison.OrdinalIgnoreCase);

        var name = principal.FindFirstValue("name")
            ?? principal.FindFirstValue(ClaimTypes.Name)
            ?? email;

        var picture = principal.FindFirstValue("picture");
        var hostedDomain = principal.FindFirstValue("hd");

        return new AuthenticatedUser(userId, email, emailVerified, name, picture, hostedDomain);
    }

    public static AuthenticatedUser GetRequiredAuthenticatedUser(this ClaimsPrincipal principal) =>
        principal.GetAuthenticatedUser()
        ?? throw new InvalidOperationException("Authenticated user is missing the required 'sub' claim.");
}

public sealed class GoogleAccountAccessRequirement : IAuthorizationRequirement;

/// <summary>
/// Enforces verified Google subject/email claims and optional AllowedDomains / AllowedEmails restrictions.
/// </summary>
public sealed class GoogleAccountAccessHandler(IOptionsMonitor<GoogleAuthOptions> optionsMonitor)
    : AuthorizationHandler<GoogleAccountAccessRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        GoogleAccountAccessRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated != true)
            return Task.CompletedTask;

        var user = context.User.GetAuthenticatedUser();
        if (user is null)
        {
            context.Fail(new AuthorizationFailureReason(this, "Google ID token is missing a valid subject ('sub') claim."));
            return Task.CompletedTask;
        }

        var options = optionsMonitor.CurrentValue;
        if (options.RequireVerifiedEmail && (string.IsNullOrWhiteSpace(user.Email) || !user.EmailVerified))
        {
            context.Fail(new AuthorizationFailureReason(this, "A verified Google email address is required."));
            return Task.CompletedTask;
        }

        var allowedEmails = options.NormalizedAllowedEmails;
        var allowedDomains = options.NormalizedAllowedDomains;

        // Open to any Google account when no allowlist is configured.
        if (allowedEmails.Count == 0 && allowedDomains.Count == 0)
        {
            context.Succeed(requirement);
            return Task.CompletedTask;
        }

        var emailAllowed = !string.IsNullOrWhiteSpace(user.Email) &&
            allowedEmails.Any(e => string.Equals(e, user.Email, StringComparison.OrdinalIgnoreCase));

        var emailDomain = ExtractEmailDomain(user.Email);
        var hostedDomainAllowed = !string.IsNullOrWhiteSpace(user.HostedDomain) &&
            allowedDomains.Any(d => string.Equals(d, user.HostedDomain, StringComparison.OrdinalIgnoreCase));
        var emailDomainAllowed = user.EmailVerified &&
            !string.IsNullOrWhiteSpace(emailDomain) &&
            allowedDomains.Any(d => string.Equals(d, emailDomain, StringComparison.OrdinalIgnoreCase));

        if (emailAllowed || hostedDomainAllowed || emailDomainAllowed)
        {
            context.Succeed(requirement);
        }
        else
        {
            context.Fail(new AuthorizationFailureReason(
                this,
                $"The Google account '{user.Email}' is not authorized to access this DocIntel instance."));
        }

        return Task.CompletedTask;
    }

    private static string? ExtractEmailDomain(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
            return null;

        var atIndex = email.LastIndexOf('@');
        return atIndex > 0 && atIndex < email.Length - 1
            ? email[(atIndex + 1)..]
            : null;
    }
}

/// <summary>
/// Writes structured JSON error bodies for 403 Forbidden responses so SPA and API clients
/// receive actionable authorization failure messages.
/// </summary>
public sealed class JsonAuthorizationMiddlewareResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _defaultHandler = new();

    public async Task HandleAsync(
        RequestDelegate next,
        HttpContext context,
        AuthorizationPolicy policy,
        PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Forbidden)
        {
            var reason = authorizeResult.AuthorizationFailure?.FailureReasons.FirstOrDefault()?.Message
                ?? "You are not authorized to access this resource.";

            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { Message = reason });
            return;
        }

        await _defaultHandler.HandleAsync(next, context, policy, authorizeResult);
    }
}

public static class GoogleAuthServiceCollectionExtensions
{
    public static IServiceCollection AddGoogleAuthentication(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var section = configuration.GetSection(GoogleAuthOptions.SectionName);
        services.Configure<GoogleAuthOptions>(section);

        services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer();

        services
            .AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<GoogleAuthOptions>>((options, googleOptionsAccessor) =>
            {
                var googleOptions = googleOptionsAccessor.Value;

                options.Authority = GoogleAuthDefaults.Authority;
                options.MetadataAddress = GoogleAuthDefaults.MetadataAddress;
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuers = [GoogleAuthDefaults.Authority, "accounts.google.com"],
                    ValidateAudience = true,
                    ValidAudiences = googleOptions.IsConfigured ? [googleOptions.ClientId.Trim()] : [],
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    NameClaimType = "name",
                    RoleClaimType = "role"
                };

                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        var current = context.HttpContext.RequestServices
                            .GetRequiredService<IOptionsMonitor<GoogleAuthOptions>>()
                            .CurrentValue;

                        if (!current.IsConfigured &&
                            context.Request.Headers.ContainsKey("Authorization"))
                        {
                            context.Fail("Google authentication is not configured on the server (missing Authentication:Google:ClientId).");
                        }

                        return Task.CompletedTask;
                    },
                    OnChallenge = async context =>
                    {
                        // Suppress default empty 401 body and return structured JSON while preserving WWW-Authenticate.
                        context.HandleResponse();

                        var current = context.HttpContext.RequestServices
                            .GetRequiredService<IOptionsMonitor<GoogleAuthOptions>>()
                            .CurrentValue;

                        var message = !current.IsConfigured
                            ? "Google authentication is not configured on the server. Set Authentication:Google:ClientId."
                            : context.AuthenticateFailure is SecurityTokenExpiredException
                                ? "Google ID token has expired. Please sign in again."
                                : !string.IsNullOrWhiteSpace(context.ErrorDescription)
                                    ? context.ErrorDescription
                                    : "Authentication required. Provide a valid Google ID token in the Authorization: Bearer header.";

                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        context.Response.Headers.WWWAuthenticate = string.IsNullOrWhiteSpace(context.Error)
                            ? "Bearer realm=\"DocIntel\""
                            : $"Bearer realm=\"DocIntel\", error=\"{context.Error.Replace("\"", string.Empty)}\"";

                        await context.Response.WriteAsJsonAsync(new { Message = message });
                    }
                };
            });

        services.AddSingleton<IAuthorizationHandler, GoogleAccountAccessHandler>();
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, JsonAuthorizationMiddlewareResultHandler>();

        services.AddAuthorizationBuilder()
            .AddPolicy(GoogleAuthDefaults.PolicyName, policy =>
                policy
                    .RequireAuthenticatedUser()
                    .AddRequirements(new GoogleAccountAccessRequirement()));

        return services;
    }
}
