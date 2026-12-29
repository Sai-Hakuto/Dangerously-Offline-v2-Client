using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using UiText = DangerouslyOffline.OnlineClient.UiText;

namespace DangerouslyOffline.Launcher.Host;

/// <summary>
/// The sidecar's HTTP API (REWORK-SPEC.md section 3): Kestrel on 127.0.0.1 only, a random port, a per-run bearer token compared in constant
/// time, CORS limited to the Tauri WebView origins (and the Vite dev page), JSON in camelCase, SSE on /api/events.
/// </summary>
public static class HostApi
{
    public static readonly string[] DefaultOrigins = ["http://tauri.localhost", "https://tauri.localhost", "tauri://localhost", "http://localhost:5179"];

    public static async Task<(WebApplication App, int Port)> StartAsync(LauncherHost host, string token, IReadOnlyList<string>? origins = null, int port = 0)
    {
        if (token.Length < 32) throw new ArgumentException("The sidecar token must have at least 32 characters.");
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders(); // request logs could carry bodies; nothing is logged
        builder.WebHost.ConfigureKestrel(kestrel => { kestrel.Listen(System.Net.IPAddress.Loopback, port); kestrel.AddServerHeader = false; kestrel.Limits.MaxRequestBodySize = 256 * 1024; });
        builder.Services.AddCors(cors => cors.AddDefaultPolicy(policy => policy.WithOrigins([.. origins ?? DefaultOrigins])
            .WithHeaders("Authorization", "Content-Type", "Accept").WithMethods("GET", "POST", "PUT", "DELETE")));
        var app = builder.Build();
        app.UseCors();
        var expected = Encoding.UTF8.GetBytes("Bearer " + token);
        app.Use(async (context, next) =>
        {
            if (HttpMethods.IsOptions(context.Request.Method)) { await next(context); return; }
            var header = Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString());
            if (!CryptographicOperations.FixedTimeEquals(header, expected)) { await Error(context, 401, "Access denied."); return; }
            try { await next(context); }
            catch (RegistrationException error) when (!context.Response.HasStarted)
            {
                await Error(context, error.Failure switch
                {
                    RegistrationFailure.InvalidInput or RegistrationFailure.Rejected or RegistrationFailure.TooLarge => 400,
                    RegistrationFailure.RateLimited => 429, RegistrationFailure.Closed or RegistrationFailure.InviteRejected => 403,
                    RegistrationFailure.Duplicate => 409, _ => 502
                }, error.Message, RegistrationCode(error));
            }
            catch (SetupRefusedException error) when (!context.Response.HasStarted) { await Error(context, 409, error.Message, error.Code, error.Change); }
            catch (Exception error) when (!context.Response.HasStarted)
            {
                var status = error switch
                {
                    KeyNotFoundException => 404, HostBusyException => 409, InvalidDataException or JsonException or ArgumentException or BadHttpRequestException => 400,
                    OperationCanceledException => 499, _ => 500
                };
                await Error(context, status, status == 500 ? UiText.Tr("Внутренняя ошибка службы лаунчера: {0}", "Internal launcher service error: {0}", error.GetType().Name) : error.Message);
            }
        });
        Map(app, host);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return (app, new Uri(address).Port);
    }

    private static void Map(WebApplication app, LauncherHost host)
    {
        static IResult Ok(object value) => Results.Text(JsonSerializer.Serialize(value, LauncherHost.Json), "application/json; charset=utf-8");
        static async Task<LaunchProfile> ProfileBody(HttpRequest request)
        {
            var body = await JsonNode.ParseAsync(request.Body) as JsonObject ?? throw new InvalidDataException("A JSON object was expected.");
            var node = body["profile"] ?? throw new InvalidDataException("Missing field profile.");
            var profile = node.Deserialize<LaunchProfile>(ProfileStore.Options) ?? throw new InvalidDataException("Empty profile.");
            if (profile.NewerMembers is { Count: > 0 } unknown) throw new InvalidDataException("Unknown profile field " + unknown.Keys.First() + ".");
            return profile with { NewerMembers = null };
        }
        static async Task<JsonObject> Body(HttpRequest request)
            => request.ContentLength is 0 ? [] : await JsonNode.ParseAsync(request.Body) as JsonObject ?? throw new InvalidDataException("A JSON object was expected.");
        // A member that is absent or null gives null; any other non-string value is a 400, not a 500.
        static string? Text(JsonObject body, string key) => body[key] switch
        {
            null => null,
            JsonValue value when value.TryGetValue<string>(out var text) => text,
            _ => throw new InvalidDataException("Field " + key + " must be a string.")
        };
        static string Required(JsonObject body, string key) => Text(body, key) ?? throw new InvalidDataException("Missing field " + key + ".");
        static bool Flag(JsonObject body, string key) => body[key] switch
        {
            null => false,
            JsonValue value when value.TryGetValue<bool>(out var flag) => flag,
            _ => throw new InvalidDataException("Field " + key + " must be true or false.")
        };

        app.MapGet("/api/state", () => Ok(host.State()));
        // The signed update channel (docs/release/UPDATE-CHANNEL-SPEC.md). A refusal (nothing to install, a game running) is a 409.
        app.MapGet("/api/update", () => Ok(host.UpdateState()));
        app.MapPost("/api/update/check", async (HttpRequest request, CancellationToken cancel) =>
        {
            var manual = (await Body(request))["manual"] switch
            {
                null => false, JsonValue value when value.TryGetValue<bool>(out var flag) => flag, _ => throw new InvalidDataException("Field manual must be a boolean.")
            };
            return Ok(await host.CheckUpdateAsync(manual, cancel));
        });
        app.MapPost("/api/update/channel", async (HttpRequest request, CancellationToken cancel) =>
            (await Body(request))["test"] is JsonValue value && value.TryGetValue<bool>(out var on) ? Ok(await host.SetTestChannelAsync(on, cancel))
                : throw new InvalidDataException("Field test must be a boolean."));
        app.MapPost("/api/update/download", () => Ok(host.DownloadUpdate()));
        app.MapPost("/api/update/install", () => Ok(host.InstallUpdate()));
        app.MapPost("/api/setup/uninstall", (HttpRequest request) =>
        {
            if (request.QueryString.HasValue || request.ContentLength is > 0 || request.Headers.ContainsKey("Transfer-Encoding"))
                throw new ArgumentException("Uninstall does not accept parameters.");
            return Ok(host.OpenUninstall());
        });
        app.MapGet("/api/profiles/{name}/mods",async (string name,CancellationToken ct) =>
            Ok(await host.ManageMods(name,new JsonObject { ["action"]="list" },ct)));
        app.MapPut("/api/profiles/{name}/mods",async (string name,HttpRequest request,CancellationToken ct) => {
            var form=await Body(request);
            if(form["enabled"] is not JsonValue flag || !flag.TryGetValue<bool>(out var enabled))
                throw new InvalidDataException("Expected a boolean enabled field.");
            return Ok(await host.ManageMods(name,new JsonObject { ["action"]="toggle",["id"]=Required(form,"id"),
                ["version"]=Required(form,"version"),["enabled"]=enabled },ct));
        });
        app.MapDelete("/api/profiles/{name}/mods",async (string name,HttpRequest request,CancellationToken ct) => {
            var form=await Body(request);
            return Ok(await host.ManageMods(name,new JsonObject { ["action"]="delete", ["id"]=Required(form,"id"),
                ["version"]=Required(form,"version") },ct));
        });
        app.MapPost("/api/profiles/{name}/mods",async (string name,HttpRequest request,CancellationToken ct) => {
            if(request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = PlayerMods.MaxBytes;
            using var bytes=new MemoryStream();
            await request.Body.CopyToAsync(bytes,ct);
            if(bytes.Length is 0 or > PlayerMods.MaxBytes) throw new InvalidDataException("Invalid .edomod file size.");
            return Ok(await host.ManageMods(name,new JsonObject { ["action"]="import",
                ["data"]=Convert.ToBase64String(bytes.GetBuffer(),0,(int)bytes.Length) },ct));
        });
        // Server-owned mod sets (docs/mods/SERVER-MODS-S1.md). No password here: the admin operations go through the Tauri shell's admin route.
        app.MapGet("/api/profiles/{name}/server-mods/notice", async (string name, CancellationToken ct) => Ok(await host.ServerModsNoticeAsync(name, ct)));
        app.MapPost("/api/profiles/{name}/server-mods/notice", (string name) => { host.AcknowledgeServerMods(name); return Ok(new { ok = true }); });
        app.MapGet("/api/server-mods/library", async (CancellationToken ct) => Ok(await host.ServerModsLibraryAsync(ct)));
        app.MapPost("/api/server-mods/library", async (HttpContext context) =>
        {
            if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = ServerMods.MaxPackageBytes;
            using var bytes = new MemoryStream();
            await context.Request.Body.CopyToAsync(bytes, context.RequestAborted);
            return Ok(await host.ImportServerModAsync(bytes.ToArray(), context.RequestAborted));
        });
        app.MapPost("/api/profiles/{name}/server-mods/compose", async (string name, HttpRequest request, CancellationToken ct) =>
        {
            var body = await Body(request);
            if (body["packages"] is not JsonArray list || list.Any(item => item is not JsonValue value || !value.TryGetValue<string>(out _)))
                throw new InvalidDataException("Field packages must be a list of SHA-256 texts.");
            return Ok(await host.ComposeServerModsAsync(name, list.Select(item => item!.GetValue<string>()).ToArray(), ct));
        });
        // What a new profile starts with, so that the player does not have to find the folders.
        app.MapGet("/api/profile-defaults", async (CancellationToken cancel) =>
        {
            var (buildDirectory, gameExecutable) = await host.ProfileDefaultsAsync(cancel);
            return Ok(new { buildDirectory, gameExecutable });
        });
        // Asked by the dialog before it saves: does the chosen build folder hold the game client (LaunchBuild.HoldsClient)?
        app.MapPost("/api/client-folder", async (HttpRequest request) =>
            Ok(new { ok = LaunchBuild.HoldsClient(Text(await Body(request), "directory")) }));
        app.MapPost("/api/profiles", async (HttpRequest request) => Ok(host.Create(await ProfileBody(request))));
        app.MapPut("/api/profiles/{name}", async (string name, HttpRequest request) => Ok(host.Update(name, await ProfileBody(request))));
        app.MapPut("/api/profiles/{name}/terminal", async (string name, HttpRequest request) =>
        {
            var node = (await Body(request))["terminal"] ?? throw new InvalidDataException("Missing field terminal.");
            var settings = node.Deserialize<DangerouslyOffline.OnlineClient.TerminalSettings>(new JsonSerializerOptions(JsonSerializerDefaults.Web)
                { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow }) ?? throw new InvalidDataException("Empty terminal settings.");
            return Ok(host.SetTerminal(name, settings));
        });
        app.MapPut("/api/ui-language", async (HttpRequest request) =>
            Ok(new { uiLanguage = host.SetUiLanguage(Text(await Body(request), "language") ?? throw new InvalidDataException("Missing field language.")) }));
        app.MapPut("/api/profiles/{name}/language", async (string name, HttpRequest request) =>
            Ok(new { changed = host.SetLanguage(name, Text(await Body(request), "language") ?? throw new InvalidDataException("Missing field language.")) }));
        app.MapPut("/api/profiles/{name}/core-chance", async (string name, HttpRequest request) =>
        {
            var body = await Body(request);
            if (!body.ContainsKey("chance")) throw new InvalidDataException("Missing field chance.");
            var node = body["chance"];
            if (node is null) return Ok(host.SetCoreChance(name, null));
            return node is JsonValue value && value.TryGetValue<double>(out var chance) ? Ok(host.SetCoreChance(name, (float)chance)) : throw new InvalidDataException("chance must be a number or null.");
        });
        app.MapPost("/api/register/probe", async (HttpRequest request, CancellationToken cancel) =>
        {
            var (address, pin) = await CertificateProbe.ProbeAsync(Required(await Body(request), "address"), cancel);
            return Ok(new { address, pin });
        });
        app.MapPost("/api/register/options", async (HttpRequest request, CancellationToken cancel) =>
        {
            var body = await Body(request);
            var (address, pin) = RemoteRegistration.Normalize(Required(body, "address"), Required(body, "pin"));
            return Ok(await RemoteRegistration.GetOptionsAsync(address, pin, cancel));
        });
        // What the wizard asks for this server: the administrator role.
        app.MapPost("/api/register/pilot", async (HttpRequest request) =>
        {
            var body = await Body(request);
            return Ok(host.PilotCreation(Required(body, "address"), Required(body, "pin")));
        });
        // Called by the Tauri shell (it holds the password); a refused registration is a 200 {ok:false, error, code, retryAfter}.
        app.MapPost("/api/register", async (HttpRequest request, CancellationToken cancel) =>
        {
            var body = await Body(request);
            // Every other field is read (and may fail) before the password is copied, so the finally always clears the copy.
            var (address, pin, email, commander, gender, start, ship, invite, template) = (Required(body, "address"), Required(body, "pin"),
                Required(body, "email"), Required(body, "commanderName"), Required(body, "gender"), Required(body, "startId"), Required(body, "shipId"),
                Text(body, "inviteCode"), Text(body, "templateName"));
            var administrator = Flag(body, "administrator");
            var passwordText = Required(body, "password");
            var password = passwordText.ToCharArray();
            try
            {
                var registration = new RegistrationRequest
                { Email = email, Password = password, CommanderName = commander, Gender = gender, StartId = start, ShipId = ship, InviteCode = invite };
                var (profile, result) = await host.RegisterAsync(address, pin, registration, template, cancellation: cancel);
                // The account exists from here on: a role that could not be given is told, never a failed registration.
                var refused = administrator ? await host.MakeAdministratorAsync(profile.Name, cancel) : null;
                return Ok(new { ok = true, profile, commanderName = result.CommanderName, email = result.Email, serverKey = profile.ServerKey,
                    administrator = administrator ? refused is null : (bool?)null, administratorError = refused });
            }
            catch (RegistrationException error)
            { return Ok(new { ok = false, error = error.Message, code = RegistrationCode(error), retryAfter = error.RetryAfterSeconds }); }
            finally { Array.Clear(password); }
        });
        // Profiles of the old type (docs/release/OLD-PROFILES.md). Called by the Tauri shell only: it generates and saves the password.
        app.MapPost("/api/old-profiles/plan", async (CancellationToken cancel) => Ok(await host.PlanOldProfilesAsync(cancel)));
        app.MapPost("/api/old-profiles/convert", async (HttpRequest request, CancellationToken cancel) =>
        {
            var body = await Body(request);
            return Ok(await host.ConvertOldProfilesAsync(Text(body, "password"), cancel, serverKey: Text(body, "serverKey")));
        });
        // The setup checklist (RELEASE-ONBOARDING-SPEC.md 2.1, 4.6; P1). A refusal in the current state is a 409 {error, code}.
        app.MapGet("/api/setup", async (CancellationToken cancel) => Ok(await host.SetupViewAsync(cancel)));
        app.MapPost("/api/setup/game", async (HttpRequest request, CancellationToken cancel) => Ok(await host.SetupGameAsync(Text(await Body(request), "folder"), cancel)));
        app.MapPost("/api/setup/server", async (HttpRequest request, CancellationToken cancel) =>
        {
            var body = await Body(request);
            var confirm = body["confirmChange"] switch
            {
                null => false, JsonValue value when value.TryGetValue<bool>(out var flag) => flag, _ => throw new InvalidDataException("Field confirmChange must be a boolean.")
            };
            return Ok(await host.SetupServerAsync(Required(body, "mode"), Text(body, "connection"), Text(body, "address"), Text(body, "pin"), confirm, cancel));
        });
        // Called by the Tauri shell only (it holds the password and saves it when asked and the reply is ok).
        app.MapPost("/api/setup/server/admin", async (HttpRequest request, CancellationToken cancel) =>
        {
            var body = await Body(request);
            var email = Required(body, "email");
            var passwordText = Required(body, "password");
            if (passwordText.Length > LauncherHost.MaximumAdminPassword) throw new InvalidDataException("The password is too long.");
            var password = passwordText.ToCharArray();
            try { return Ok(await host.SetupAdminAsync(email, password, cancel)); }
            finally { Array.Clear(password); }
        });
        app.MapPost("/api/setup/verify", async (CancellationToken cancel) => Ok(await host.SetupVerifyAsync(cancel)));
        app.MapPost("/api/setup/shortcut", async (CancellationToken cancel) => Ok(await host.SetupShortcutAsync(cancel)));
        app.MapPost("/api/setup/finish", async (CancellationToken cancel) => Ok(await host.SetupFinishAsync(cancel)));
        app.MapPost("/api/setup/navigate", async (HttpRequest request, CancellationToken cancel) =>
        {
            var body = await Body(request);
            int? step = body["step"] switch
            {
                null => null, JsonValue value when value.TryGetValue<int>(out var number) => number, _ => throw new InvalidDataException("Field step must be a number.")
            };
            return Ok(await host.SetupNavigateAsync(Required(body, "action"), step, cancel));
        });
        app.MapPost("/api/connect/parse", async (HttpRequest request) =>
        {
            var body = await Body(request);
            return Ok(host.ParseConnection(Text(body, "text"), Text(body, "address"), Text(body, "pin")));
        });
        app.MapPost("/api/profiles/{name}/duplicate", (string name) => Ok(host.Duplicate(name)));
        app.MapDelete("/api/profiles/{name}", (string name) => Ok(new { deleted = true, orphanedServerKeys = host.Delete(name) }));
        app.MapPost("/api/select", async (HttpRequest request) =>
        {
            host.Select(Required(await Body(request), "name")); return Ok(new { ok = true });
        });
        app.MapPost("/api/profiles/{name}/check", async (string name, CancellationToken cancel) => Ok(await host.CheckAsync(name, cancel)));
        app.MapGet("/api/profiles/{name}/health", async (string name, CancellationToken cancel) => Ok(await host.HealthAsync(name, cancel)));
        app.MapGet("/api/profiles/{name}/summary", (string name) => host.Summary(name) is { } summary ? Ok(summary) : Results.NoContent());
        app.MapPost("/api/profiles/{name}/summary", async (string name, HttpRequest request, CancellationToken cancel) =>
        {
            var body = await Body(request);
            return Ok(await host.RefreshSummaryAsync(name, Text(body, "password") ?? "", cancel, Text(body, "serverKey")));
        });
        // Called by the Tauri shell only (it holds the password). A server refusal is a 200 {ok:false, status, code, error}.
        app.MapPost("/api/profiles/{name}/director", async (string name, HttpRequest request, CancellationToken cancel) =>
        {
            var body = await Body(request);
            if (body["request"] is not JsonObject command) throw new InvalidDataException("Missing scenario command.");
            body.Remove("request");
            return Ok(await host.DirectorAsync(name, Required(body, "password"), Required(body, "serverKey"), command, cancel));
        });
        app.MapPost("/api/profiles/{name}/test-pilot", async (string name, HttpRequest request, CancellationToken cancel) =>
        {
            var body = await Body(request);
            return Ok(await host.TestPilotAsync(name, Text(body, "password") ?? "", Required(body, "serverKey"), body, cancel));
        });
        app.MapPost("/api/profiles/{name}/admin", async (string name, HttpRequest request, CancellationToken cancel) =>
        {
            var body = await Body(request);
            var operation = Required(body, "operation");
            if (operation is not ("read" or "stage" or "discard" or "apply" or "restart" or "registration"
                or "local.start" or "local.stop" or "mods.read" or "mods.upload" or "mods.stage" or "mods.discard" or "mods.apply")) throw new InvalidDataException("Unknown operation.");
            if (body["arguments"] is not (null or JsonObject)) throw new InvalidDataException("Field arguments must be an object.");
            if (operation == "registration" && body["arguments"] is JsonObject args &&
                args.Any(pair => pair.Key != "accepting" || pair.Value is not JsonValue value || !value.TryGetValue<bool>(out _)))
                throw new InvalidDataException("Expected a boolean accepting field.");
            return Ok(await host.AdminAsync(name, Text(body, "password") ?? "", Text(body, "serverKey"), operation, body["arguments"] as JsonObject, cancel));
        });
        // Alarm mode (docs/ALARM-MODE.md). Called by the Tauri shell only (it holds the password). A server refusal is a 200 {ok:false, status, code, error}.
        app.MapPost("/api/profiles/{name}/alarm", async (string name, HttpRequest request, CancellationToken cancel) =>
        {
            var body = await Body(request);
            var operation = Required(body, "operation");
            if (operation is not ("status" or "rescue")) throw new InvalidDataException("Unknown operation.");
            var dryRun = true;
            if (body["dryRun"] is not null && (body["dryRun"] is not JsonValue flag || !flag.TryGetValue(out dryRun))) throw new InvalidDataException("Field dryRun must be a boolean.");
            return Ok(await host.AlarmAsync(name, Text(body, "password") ?? "", Text(body, "serverKey"), operation, dryRun, Text(body, "requestId"), cancel));
        });
        app.MapPost("/api/session/start", async (HttpRequest request) =>
        {
            var body = await Body(request);
            // Not tied to the request: a dropped HTTP call must not abort a half-started game; Stop cancels it.
            // serverKey is sent by the Tauri shell only when the password came from the vault (checked against the profile).
            return Ok(await host.StartAsync(Required(body, "name"), Text(body, "password"), CancellationToken.None, Text(body, "serverKey")));
        });
        app.MapPost("/api/session/stop", async () => { await host.StopAsync(); return Ok(new { ok = true }); });
        // The crash report (docs/release/CRASH-REPORT-SPEC.md): the preview lists files by opaque id; the build takes the ticked ids, never paths.
        app.MapGet("/api/crash-report", async (CancellationToken cancel) => Ok(await host.CrashReportPreviewAsync(cancel)));
        app.MapPost("/api/crash-report", async (HttpRequest request, CancellationToken cancel) =>
        {
            var body = await Body(request);
            if (body["include"] is not JsonArray list || list.Count > 256 || list.Any(item => item is not JsonValue value || !value.TryGetValue<string>(out _)))
                throw new InvalidDataException("Field include must be a list of item ids.");
            var included = list.Select(item => item!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            return Ok(await host.BuildCrashReportAsync(Required(body, "planId"), included, cancel));
        });
        app.MapGet("/api/events", async (HttpContext context) =>
        {
            context.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
            context.Response.Headers.CacheControl = "no-cache";
            var cancel = context.RequestAborted;
            var reader = host.Subscribe(cancel);
            await context.Response.WriteAsync(": edo-launcher\n\n", cancel);
            await context.Response.Body.FlushAsync(cancel);
            Task<bool>? next = null;
            try
            {
                while (!cancel.IsCancellationRequested)
                {
                    next ??= reader.WaitToReadAsync(cancel).AsTask();
                    if (await Task.WhenAny(next, Task.Delay(TimeSpan.FromSeconds(15), cancel)) != next)
                    { await context.Response.WriteAsync(": ping\n\n", cancel); await context.Response.Body.FlushAsync(cancel); continue; }
                    if (!await next) break;
                    next = null;
                    while (reader.TryRead(out var frame)) await context.Response.WriteAsync(frame, cancel);
                    await context.Response.Body.FlushAsync(cancel);
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    /// <summary>The wizard's error code: the failure kind, with "duplicate" split into e-mail or commander name when the server said which.</summary>
    public static string RegistrationCode(RegistrationException error)
    {
        if (error.Failure == RegistrationFailure.Duplicate && error.InnerException is { } inner)
        {
            if (inner is DangerouslyOffline.OnlineClient.GameServerException { Code: "email_taken" }) return "duplicateEmail";
            if (inner is DangerouslyOffline.OnlineClient.GameServerException { Code: "name_taken" }) return "duplicateName";
            var text = inner.Message;
            if (text.Contains("email", StringComparison.OrdinalIgnoreCase)) return "duplicateEmail";
            if (text.Contains("commander name", StringComparison.OrdinalIgnoreCase) || text.Contains("name is already", StringComparison.OrdinalIgnoreCase)) return "duplicateName";
        }
        var name = error.Failure.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private static Task Error(HttpContext context, int status, string message, string? code = null, ConnectionChange? change = null)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        object body = code is null ? new { error = message } : change is null ? new { error = message, code } : new { error = message, code, change };
        return context.Response.WriteAsync(JsonSerializer.Serialize(body, LauncherHost.Json));
    }
}
