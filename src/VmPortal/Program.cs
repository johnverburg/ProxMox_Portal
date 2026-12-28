using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using VmPortal.Api;
using VmPortal.Core;
using VmPortal.Proxmox;

if (args.FirstOrDefault() == "set-secret") return Secrets.SetFromConsole(args);

var builder = WebApplication.CreateBuilder(args);
// Settings live outside the web folder, so a new version never overwrites them.
builder.Configuration.AddJsonFile(Path.Combine(Secrets.DataPath, "portal.json"), optional: false);
builder.Configuration.AddInMemoryCollection(Secrets.Load());

var portal = builder.Configuration.GetSection("Portal").Get<PortalOptions>() ?? new();
var entra = builder.Configuration.GetSection("Entra").Get<EntraOptions>() ?? new();
var updates = builder.Configuration.GetSection("Update").Get<UpdateOptions>() ?? new();
var proxmox = builder.Configuration.GetSection("Proxmox").Get<ProxmoxOptions>() ?? new();

void Need(bool ok, string message) { if (!ok) throw new InvalidOperationException("Configuration: " + message); }
Need(Uri.TryCreate(portal.PublicUrl, UriKind.Absolute, out var url) && url.Scheme == "https" && url.AbsolutePath == "/", "Portal:PublicUrl must be an https address without a path.");
Need(Guid.TryParse(entra.TenantId, out _) && Guid.TryParse(entra.ClientId, out _), "Entra:TenantId and Entra:ClientId must be GUIDs.");
Need(entra.CertificateThumbprint.Length > 0 || entra.ClientSecret.Length > 0, "set Entra:CertificateThumbprint, or store Entra:ClientSecret with set-secret.");
Need(proxmox.Hosts.Length > 0 && proxmox.Password.Length > 0, "fill in Proxmox:Hosts and store Proxmox:Password with set-secret.");

var services = builder.Services;
Secrets.Configure(services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(Secrets.DataPath, "keys"))));
var credential = new EntraCredential(entra);
services.AddSingleton(portal).AddSingleton(entra).AddSingleton(proxmox).AddSingleton(credential).AddSingleton(updates).AddSingleton<UpdateService>().AddSingleton<CertificateService>()
    .AddSingleton<Store>().AddSingleton<AuditLog>().AddSingleton<EntraDirectory>().AddSingleton<MembershipCheck>()
    .AddSingleton<ProxmoxClient>().AddSingleton<HostNameFilter>().AddSingleton<VmService>()
    .AddSingleton<TaskTracker>().AddSingleton<HardwareService>().AddSingleton<ConsoleService>();
services.AddHttpClient("graph", c => c.Timeout = TimeSpan.FromSeconds(20));
services.AddHttpClient("updates", c => c.Timeout = TimeSpan.FromSeconds(20));
services.AddHsts(o => o.MaxAge = TimeSpan.FromDays(180));

services.AddAuthentication(o =>
{
    o.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    o.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
})
.AddCookie(o =>
{
    o.Cookie.Name = "__Host-VmPortal";
    o.Cookie.HttpOnly = true;
    o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    o.Cookie.SameSite = SameSiteMode.Lax;
    o.ExpireTimeSpan = TimeSpan.FromHours(portal.SessionHours);
    o.SlidingExpiration = false; // group membership is checked again at every new login
    o.Events.OnValidatePrincipal = async c =>
    {
        if (c.Principal is null || PortalUser.From(c.Principal) is not { } user) return;
        if (await c.HttpContext.RequestServices.GetRequiredService<MembershipCheck>().StillAllowedAsync(user, c.Properties.IssuedUtc, c.HttpContext.RequestAborted)) return;
        c.HttpContext.RequestServices.GetRequiredService<AuditLog>().Write(user, "Sessie beëindigd", null, null, "niet meer in de groep");
        c.RejectPrincipal();
        await c.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    };
    o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = 403; return Task.CompletedTask; };
})
.AddOpenIdConnect(o =>
{
    o.Authority = $"{entra.Authority}/{entra.TenantId}/v2.0";
    o.ClientId = entra.ClientId;
    if (!credential.UsesCertificate) o.ClientSecret = entra.ClientSecret;
    o.ResponseType = OpenIdConnectResponseType.Code;
    o.ResponseMode = OpenIdConnectResponseMode.Query;
    o.UsePkce = true;
    o.MapInboundClaims = false;
    o.SaveTokens = false;
    o.UseTokenLifetime = false;
    o.CallbackPath = "/signin-oidc";
    o.SignedOutCallbackPath = "/signout-callback-oidc";
    o.SignedOutRedirectUri = "/signed-out.html";
    o.Scope.Clear(); o.Scope.Add("openid"); o.Scope.Add("profile");
    o.TokenValidationParameters.NameClaimType = "name";
    o.TokenValidationParameters.RoleClaimType = "roles";
    o.Events.OnAuthorizationCodeReceived = c =>
    {
        if (credential.UsesCertificate)
        {
            c.TokenEndpointRequest!.ClientAssertionType = EntraCredential.AssertionType;
            c.TokenEndpointRequest.ClientAssertion = credential.CreateAssertion();
        }
        return Task.CompletedTask;
    };
    o.Events.OnTokenValidated = c =>
    {
        // Keep only what the portal needs in the cookie.
        var p = c.Principal!;
        var id = new ClaimsIdentity("Entra", "name", "roles");
        void Copy(string from, string to) { if (p.FindFirst(from)?.Value is { } v) id.AddClaim(new(to, v)); }
        Copy("oid", "oid"); Copy("name", "name"); Copy("preferred_username", "upn");
        foreach (var r in p.FindAll("roles").Where(r => r.Value is Roles.User or Roles.Admin)) id.AddClaim(new("roles", r.Value));
        c.Principal = new ClaimsPrincipal(id);
        if (PortalUser.From(c.Principal) is not { } user)
        {
            c.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>().LogWarning("Inlog zonder portalrol geweigerd: {Upn}", id.FindFirst("upn")?.Value);
            c.HandleResponse();
            c.Response.Redirect("/no-access.html");
            return Task.CompletedTask;
        }
        c.HttpContext.RequestServices.GetRequiredService<Store>().RecordLogin(user);
        c.HttpContext.RequestServices.GetRequiredService<AuditLog>().Write(user, "Inloggen", null, null, user.IsAdmin ? "beheerder" : "gebruiker");
        return Task.CompletedTask;
    };
    o.Events.OnRemoteFailure = c =>
    {
        c.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>().LogWarning(c.Failure, "Inloggen via Entra mislukt");
        c.HandleResponse();
        c.Response.Redirect("/no-access.html?reason=signin");
        return Task.CompletedTask;
    };
});
services.AddAuthorizationBuilder()
    .AddPolicy(Roles.Admin, p => p.RequireAuthenticatedUser().RequireRole(Roles.Admin))
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireRole(Roles.User, Roles.Admin).Build());

var app = builder.Build();
// Resolve now: a wrong CA file or damaged permissions file must show at startup.
app.Services.GetRequiredService<ProxmoxClient>();
app.Services.GetRequiredService<Store>();
app.Services.GetRequiredService<UpdateService>().RecordVersion();

app.UseHsts();
app.Use(async (c, next) =>
{
    var h = c.Response.Headers;
    h.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data: blob:; font-src 'self'; connect-src 'self'; form-action 'self' " + entra.Authority + "; base-uri 'none'; frame-ancestors 'none'";
    h.XContentTypeOptions = "nosniff";
    h["Referrer-Policy"] = "same-origin";
    h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    var path = c.Request.Path;
    if (path.StartsWithSegments("/api") || path == "/") h.CacheControl = "no-store";
    try { await next(); }
    catch (Exception ex) when (!c.Response.HasStarted && ex is PortalException or ProxmoxException or BadHttpRequestException)
    {
        var filter = c.RequestServices.GetRequiredService<HostNameFilter>();
        var (status, message) = ex switch
        {
            PortalException p => (p.Status, p.Message),
            // The service account itself failing is an outage for the user, never a login problem of the user.
            ProxmoxException { Status: 401 } => (503, "De portal kan niet inloggen op het virtualisatieplatform. Meld dit bij een beheerder."),
            ProxmoxException p => (422, "Het platform weigert dit: " + filter.Clean(p.Message)),
            _ => (400, "De aanvraag klopt niet."),
        };
        if (ex is ProxmoxException) app.Logger.LogWarning("Proxmox meldt {Status}: {Message}", ((ProxmoxException)ex).Status, ex.Message);
        c.Response.StatusCode = status;
        await c.Response.WriteAsJsonAsync(new { error = message });
    }
});

app.UseAuthentication();
app.Use(async (c, next) =>
{
    var path = c.Request.Path;
    var isApi = path.StartsWithSegments("/api") || path.StartsWithSegments("/ws");
    // Protection against requests from other sites, on top of the SameSite cookie.
    if (!HttpMethods.IsGet(c.Request.Method) && !HttpMethods.IsHead(c.Request.Method) || c.WebSockets.IsWebSocketRequest || path.StartsWithSegments("/ws"))
        if (!string.Equals(c.Request.Headers.Origin, portal.Origin, StringComparison.OrdinalIgnoreCase)) { c.Response.StatusCode = 403; return; }
    string[] open = ["/health", "/no-access.html", "/signed-out.html", "/style.css", "/favicon.svg",
        "/js/theme.js", "/js/page.js", "/js/i18n.js", "/js/en.js"];
    if (!open.Contains(path.Value) && PortalUser.From(c.User) is null)
    {
        if (isApi) c.Response.StatusCode = 401;
        else if (c.User.Identity?.IsAuthenticated == true) c.Response.Redirect("/no-access.html");
        else await c.ChallengeAsync(new AuthenticationProperties { RedirectUri = "/" });
        return;
    }
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache" });
app.UseWebSockets();
app.UseAuthorization();

app.MapPortalApi();
app.MapGet("/health", () => "ok").AllowAnonymous();
app.MapPost("/logout", () => Results.SignOut(new AuthenticationProperties { RedirectUri = "/signed-out.html" },
    [CookieAuthenticationDefaults.AuthenticationScheme, OpenIdConnectDefaults.AuthenticationScheme]));
app.Map("/ws/console/{id}", async (string id, HttpContext c, ConsoleService console) =>
{
    if (!c.WebSockets.IsWebSocketRequest) { c.Response.StatusCode = 400; return; }
    var session = await c.AuthenticateAsync();
    await console.RelayAsync(c, PortalUser.From(c.User)!, id, session.Properties);
});
app.Run();
return 0;
