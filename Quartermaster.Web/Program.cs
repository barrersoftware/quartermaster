using System.Security.Claims;
using AspNet.Security.OAuth.Discord;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.HttpOverrides;
using Quartermaster.Core.Data;

var contentRoot = Directory.Exists(Path.Combine(Directory.GetCurrentDirectory(), "wwwroot"))
    ? Directory.GetCurrentDirectory()
    : (Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot"))
        ? AppContext.BaseDirectory
        : (Directory.Exists(Path.Combine(Directory.GetCurrentDirectory(), "Quartermaster.Web", "wwwroot"))
            ? Path.Combine(Directory.GetCurrentDirectory(), "Quartermaster.Web")
            : AppContext.BaseDirectory));

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = contentRoot,
    WebRootPath = Path.Combine(contentRoot, "wwwroot")
});

// Add service support
builder.Host.UseWindowsService(options => options.ServiceName = "QuartermasterWeb");
builder.Host.UseSystemd();

// Robust configuration loading
string configName = "appsettings.json";
string configPath = "";

if (File.Exists(configName)) configPath = Path.GetFullPath(configName);
else if (File.Exists(Path.Combine(AppContext.BaseDirectory, configName))) configPath = Path.Combine(AppContext.BaseDirectory, configName);
else if (File.Exists(Path.Combine("..", configName))) configPath = Path.GetFullPath(Path.Combine("..", configName));

if (string.IsNullOrEmpty(configPath))
{
    throw new FileNotFoundException("appsettings.json not found in current, base, or parent directory!");
}

builder.Configuration.AddJsonFile(configPath, optional: false, reloadOnChange: true);

// Add services to the container.
builder.Services.AddControllersWithViews().AddJsonOptions(options =>
{
    // HTML forms serialize all values as strings; allow reading ints/longs from JSON strings.
    options.JsonSerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString;
});
builder.Services.AddHttpClient();

// CSRF protection: expose token via cookie so JS can read and send as X-XSRF-TOKEN header
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-XSRF-TOKEN";
    options.Cookie.Name = "XSRF-TOKEN";
    options.Cookie.HttpOnly = false; // JS must be able to read this cookie
    options.Cookie.SameSite = SameSiteMode.Lax;
});
builder.Services.AddScoped<Quartermaster.Web.Services.DiscordApiService>();

// Data Services
var dbPath = builder.Configuration.GetValue<string>("Bot:DatabasePath") ?? "bot.db";
if (!Path.IsPathRooted(dbPath))
{
    dbPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(configPath) ?? AppContext.BaseDirectory, dbPath));
}
builder.Configuration["Bot:DatabasePath"] = dbPath;

var dbService = new SqliteDatabaseService(dbPath);
await dbService.InitializeDatabaseAsync();
builder.Services.AddSingleton<IDatabaseService>(dbService);

// 1. Forwarded Headers (Essential for Reverse Proxies)
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

// 2. Cookie Policy (Fixes 'Correlation failed')
builder.Services.Configure<CookiePolicyOptions>(options =>
{
    options.CheckConsentNeeded = context => false;
    options.MinimumSameSitePolicy = SameSiteMode.Lax;
});

// Authentication
builder.Services.AddAuthentication(options =>
{
    options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = DiscordAuthenticationDefaults.AuthenticationScheme;
})
.AddCookie(options =>
{
    options.LoginPath = "/login";
    options.LogoutPath = "/logout";
    options.Cookie.Name = "Quartermaster.Auth";
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = CookieSecurePolicy.None; // Required for HTTP
})
.AddDiscord(options =>
{
    options.ClientId = builder.Configuration["Discord:ClientId"] ?? "";
    options.ClientSecret = builder.Configuration["Discord:ClientSecret"] ?? "";
    
    options.CallbackPath = new PathString("/callback");
    options.SaveTokens = true;
    options.Scope.Add("guilds");
    options.Scope.Add("identify");

    // Fix correlation cookie for HTTP
    options.CorrelationCookie.SameSite = SameSiteMode.Lax;
    options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.None; // Required for HTTP
    options.CorrelationCookie.HttpOnly = true;
    options.Events.OnRedirectToAuthorizationEndpoint = context =>
    {
        var dashboardUrl = builder.Configuration["Discord:DashboardUrl"];
        if (!string.IsNullOrEmpty(dashboardUrl))
        {
            var redirectUri = $"{dashboardUrl.TrimEnd('/')}/callback";
            
            // Re-construct the redirect URL to ensure it matches the Discord Dev Portal EXACTLY
            var uri = new Uri(context.RedirectUri);
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
            var items = query.ToDictionary(kv => kv.Key, kv => kv.Value.ToString());
            
            items["redirect_uri"] = redirectUri;
            
            var newUrl = Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString("https://discord.com/api/oauth2/authorize", items as IDictionary<string, string?>);
            context.Response.Redirect(newUrl);
        }
        else
        {
            context.Response.Redirect(context.RedirectUri);
        }
        return Task.CompletedTask;
    };
});

var app = builder.Build();

app.UseForwardedHeaders();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
}
app.UseStaticFiles();

app.UseCookiePolicy();
app.UseRouting();

app.UseAuthentication();
app.UseAuthorization();

// Set XSRF-TOKEN cookie on every authenticated request so JS fetch can include it
app.Use(async (context, next) =>
{
    if (context.User.Identity?.IsAuthenticated == true)
    {
        var antiforgery = context.RequestServices.GetRequiredService<Microsoft.AspNetCore.Antiforgery.IAntiforgery>();
        var tokens = antiforgery.GetAndStoreTokens(context);
        context.Response.Cookies.Append("XSRF-TOKEN", tokens.RequestToken!, new CookieOptions
        {
            HttpOnly = false,
            SameSite = SameSiteMode.Lax,
            Secure = false
        });
    }
    await next();
});

// Set the port from configuration
var port = builder.Configuration.GetValue<int?>("Discord:Port") ?? 3000;
app.Urls.Add($"http://*:{port}");

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.Run();
