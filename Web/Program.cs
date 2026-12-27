using SprinklerWeb;
using Microsoft.AspNetCore.RateLimiting;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
{
    builder.WebHost.UseUrls("http://127.0.0.1:8889");
}
bool live = builder.Configuration["SprinklerMode"] switch
{
    null or "Simulation" => false,
    "Live" => true,
    _ => throw new InvalidOperationException("SprinklerMode must be Simulation or Live.")
};
string key = Environment.GetEnvironmentVariable("SprinklerKey") ?? "";
bool requireLogin = live || builder.Configuration.GetValue<bool>("RequireLogin");
if (requireLogin && (key.Trim().Length < 16 || key != key.Trim()))
{
    throw new InvalidOperationException("Authentication requires a SprinklerKey of at least 16 characters.");
}

builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNamingPolicy = null);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IValveOutputs>(_ => live ? new PiOutputs() : new SimulatedOutputs());
string folder = live
    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "sprinkler-web")
    : builder.Configuration["SimulationDirectory"] ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SprinklerSimulator");
var store = new ScheduleStore(folder, live);
var sessions = new DeviceSessions(folder, key, TimeProvider.System);
if (live)
{
    var tls = Path.Combine(folder, "tls");
    var certificate = X509Certificate2.CreateFromPemFile(Path.Combine(tls, "server.pem"), Path.Combine(tls, "server.key"));
    builder.WebHost.ConfigureKestrel(server =>
        server.ConfigureHttpsDefaults(https => https.ServerCertificate = certificate));
    builder.WebHost.UseUrls("http://0.0.0.0:8889", "https://0.0.0.0:8443");
}
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.AddFixedWindowLimiter("unlock", limiter =>
    {
        limiter.PermitLimit = 12;
        limiter.Window = TimeSpan.FromMinutes(1);
    });
});
builder.Services.AddSingleton(store);
builder.Services.AddSingleton<WateringController>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<WateringController>());
var app = builder.Build();
var controller = app.Services.GetRequiredService<WateringController>();

app.UseRouting();
app.UseRateLimiter();
app.Use(async (context, next) =>
{
    var request = context.Request;
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    if (HttpMethods.IsPost(request.Method) && request.Headers.TryGetValue("Origin", out var origin) &&
        !string.Equals(origin, $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = 403;
        return;
    }
    if (requireLogin && HttpMethods.IsPost(request.Method) &&
        context.GetEndpoint()?.Metadata.GetMetadata<PublicStop>() == null)
    {
        if (!request.IsHttps)
        {
            context.Response.StatusCode = 403;
            return;
        }
        bool browser = request.Headers["X-Sprinkler-Request"] == "1";
        if (request.Path.StartsWithSegments("/auth"))
        {
            if (!browser)
            {
                context.Response.StatusCode = 403;
                return;
            }
        }
        else if (!sessions.CorrectKey(request) && !(browser && sessions.Authorized(request)))
        {
            context.Response.StatusCode = 401;
            return;
        }
    }
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();
if (requireLogin)
{
    app.MapPost("/auth/unlock", (HttpContext context, DeviceSessions.Registration registration) =>
        sessions.Unlock(context, registration)).RequireRateLimiting("unlock");
    app.MapGet("/auth/devices", (HttpContext context) => sessions.List(context));
    app.MapPost("/auth/logout", (HttpContext context) => sessions.Remove(context, null));
    app.MapPost("/auth/revoke/{id:guid}", (HttpContext context, Guid id) => sessions.Remove(context, id));
}
app.MapGet("/MainPage.html", () => Results.Redirect("/"));
app.MapGet("/SprinklerControl.html", () => Results.Redirect("/"));
app.MapGet("/query/zonelist", () => controller.Setup.ZoneList);
app.MapGet("/query/programdata", () => controller.Setup);
app.MapGet("/query/programlist", () => controller.Setup.Programs);
foreach (var (path, action) in new[] { ("zonelist", "zones"), ("programdata", "programs"),
    ("automatic", "automatic"), ("schedulepause", "schedulePause"), ("import", "import") })
{
    app.MapPost("/set/" + path, (JsonElement body, HttpRequest request) =>
        controller.Update(body, request.Headers["X-Setup-Revision"].FirstOrDefault(), action));
}
app.MapGet("/query/datetime", () => Results.Text(DateTime.Now.ToString()));
app.MapGet("/query/temps", () => Results.Text("--.--|--.--"));
app.MapGet("/query/status", (HttpRequest request) =>
{
    var status = controller.Status();
    var setup = controller.Setup;
    return new
    {
        Mode = live ? "Live" : "Simulation",
        LoginRequired = requireLogin,
        Unlocked = !requireLogin || sessions.Authorized(request),
        CurrentTime = DateTime.Now.ToString(),
        ZonesOn = setup.ZoneList.Select(z => z.Id == status.Zone).ToArray(),
        setup.Revision,
        setup.AutomaticEnabled,
        status.AutomaticPausedUntil,
        AutomaticResumeLocal = status.AutomaticPausedUntil?.ToLocalTime().ToString("ddd, MMM d, yyyy HH:mm:ss"),
        ClockReady = store.ClockReady,
        TimeZone = TimeZoneInfo.Local.Id,
        LocalTime = DateTime.Now.ToString("ddd HH:mm"),
        status.ScheduleFault,
        status.ProgramName,
        status.ProgramId,
        ProgramZone = status.Step,
        status.SwitchLeft,
        RunningZone = status.Zone,
        ZoneRunSecondsLeft = status.SecondsLeft,
        DurationSeconds = status.Duration,
        Fault = status.Fault,
        IsPaused = status.PauseLeft > 0,
        ZonePauseSecondsLeft = status.PauseLeft,
        InsideTemp = "--.--",
        OutsideTemp = "--.--"
    };
});
app.MapGet("/query/allzonestatus", () =>
{
    var status = controller.Status();
    return Results.Text(string.Join(",", controller.Setup.ZoneList.Select(z => z.Id == status.Zone ? "ON" : "OFF")));
});
app.MapGet("/zone/{zone:int}/running", (int zone) => !WateringController.ValidZone(zone)
    ? Results.BadRequest() : Results.Text(controller.Status().Zone == zone ? "ON" : "OFF"));
app.MapGet("/zone/{zone:int}/timeleft", (int zone) =>
{
    var status = controller.Status();
    return !WateringController.ValidZone(zone) ? Results.BadRequest()
        : Results.Text(zone == status.Zone ? status.SecondsLeft.ToString() : "0");
});
app.MapPost("/zone/{zone:int}/ON", (int zone, int? seconds) => controller.Start(zone, seconds ?? 600));
app.MapPost("/manual/{zone:int}/off", (int zone) => controller.Stop(zone, manualOnly: true));
app.MapPost("/program/start/{id:int}", (int id) => controller.StartProgram(id));
app.MapPost("/program/pause/{minutes:int}", (int minutes) => controller.Pause(minutes));
app.MapPost("/program/unpause", () => controller.Resume());
app.MapPost("/program/runNextZone", () => controller.Next());
app.MapPost("/zone/{zone:int}/OFF", (int zone) => controller.Stop(zone)).WithMetadata(new PublicStop());
app.MapPost("/program/stop", () => controller.Stop()).WithMetadata(new PublicStop());
app.MapPost("/zones/off", () => controller.Stop()).WithMetadata(new PublicStop());
app.Run();

internal sealed class PublicStop;
