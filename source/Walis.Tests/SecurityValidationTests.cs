// Audit validation tests (run-1). These are NOT part of the product.
// They execute the "local" validation plans from the security audit's
// needs_validation findings inside an isolated Docker sandbox, so a
// source-only lead can be turned into an observed result.
// Unresolved probes assert the original defect. The OTP, HTTPS and runner reservation
// cases below are now regression tests asserting the corrected security boundary.
// A passing full run does not establish that the remaining probes have been fixed.
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Walis.Api.Services;
using Walis.Core.Actions;
using Walis.Core.Database;
using Walis.Core.Execution;
using Walis.Core.Models;
using Walis.Core.Repositories;
using Walis.Core.Security;
using Xunit;

namespace Walis.Tests;

internal static class ValidationHttp
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, string token, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        return client.SendAsync(request);
    }

    public static JobDraft Draft(string name, string viewRole, string runRole) => new(
        name, null, null, null, "main", null, null, "echo hi", 5, null,
        TriggerMode.Manual, null, false, false, ScriptModes.Source, null, null, null, viewRole, runRole);
}

public class SecurityValidationTests
{
    // Finding: JobScheduleEnricher/dst-gap-next-run-conversion-throws
    [Fact]
    public void DstGap_NextRun_ThrowsForInvalidLocalTime()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        Assert.True(zone.IsInvalidTime(new DateTime(2027, 3, 14, 2, 30, 0)));

        var job = new Job { TriggerKind = TriggerMode.Cron, Cron = "30 2 14 3 *" };
        var localNow = new DateTime(2026, 10, 31, 12, 0, 0, DateTimeKind.Unspecified);

        var ex = Record.Exception(() => JobScheduleEnricher.GetNextRun(job, zone, localNow));
        Assert.IsType<ArgumentException>(ex); // defect present on current source

        var utc = JobScheduleEnricher.GetNextRun(job, TimeZoneInfo.Utc, localNow);
        Assert.NotNull(utc); // control: UTC has no gap
    }

    // Finding: SafeRegularFile/hard-link-count-not-checked (static case)
    [Fact]
    public void ArtifactCollector_CopiesHardLinkToOutsideFile()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return;

        var root = Directory.CreateTempSubdirectory("walis-hardlink").FullName;
        try
        {
            var outside = Path.Combine(root, "outside");
            var dist = Path.Combine(root, "work", "dist");
            Directory.CreateDirectory(outside);
            Directory.CreateDirectory(dist);
            var secret = Path.Combine(outside, "walis.db");
            File.WriteAllText(secret, "DUMMY-OUTSIDE-SECRET");
            File.WriteAllText(Path.Combine(dist, "app.js"), "ok");

            Assert.Equal(0, link(secret, Path.Combine(dist, "db"))); // hard link into the workspace

            var collected = ArtifactCollector.Collect(Path.Combine(root, "work"), "dist", Path.Combine(root, "artifacts"), out _);
            var names = collected.Select(c => c.RelativePath).ToArray();
            Assert.Contains("db", names); // defect: the hard link is collected
        }
        finally { Directory.Delete(root, true); }
    }

    // Finding: SensitiveEnvironment/managed-only-environment-clear
    [Fact]
    public void SensitiveEnvironment_ManagedClear_LeavesOsEnvironIntact()
    {
        const string name = "WALIS_DUMMY_MARKER";
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)) || !File.Exists("/proc/self/environ"))
            return; // needs an exec-time marker (docker -e) on Linux

        static bool EnvironHas(string needle) => System.Text.Encoding.UTF8
            .GetString(File.ReadAllBytes("/proc/self/environ"))
            .Split('\0').Any(e => e.StartsWith(needle + "=", StringComparison.Ordinal));

        Assert.True(EnvironHas(name));
        Environment.SetEnvironmentVariable(name, null);
        Assert.Null(Environment.GetEnvironmentVariable(name)); // managed view cleared
        Assert.True(EnvironHas(name));                          // defect: OS block intact
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int link(string existing, string @new);
}

// Finding: BuildEndpoints/unpaged-build-list-visibility-filtered-after-limit
public class BuildListVisibilityValidation
{
    [Fact]
    public async Task UnpagedBuildList_LeaksHiddenJobActivity_ToViewer()
    {
        await using var factory = new WalisApiFactory();
        var (client, _, viewer) = await ValidationSetup.SignInAsync(factory);
        var jobs = factory.Services.GetRequiredService<IJobRepository>();
        var stamp = Guid.NewGuid().ToString("N");

        var visible = await jobs.CreateJobAsync(ValidationHttp.Draft($"ref {stamp}", UserRole.Viewer, UserRole.Operator));
        var hidden = await jobs.CreateJobAsync(ValidationHttp.Draft($"hidden {stamp}", UserRole.Admin, UserRole.Admin));
        await jobs.QueueBuildAsync(visible.Id, "test", "runner-never");
        await Task.Delay(150); // make the hidden build strictly newer
        await jobs.QueueBuildAsync(hidden.Id, "test", "runner-never");

        // Paged endpoint filters visibility in SQL: the viewer sees the visible build.
        var page = await (await ValidationHttp.Send(client, HttpMethod.Get, $"/api/builds/page?search={stamp}&pageSize=1", viewer))
            .Content.ReadFromJsonAsync<JsonElement>(ValidationHttp.Json);
        Assert.Equal(1, page.GetProperty("items").GetArrayLength());

        // Unpaged endpoint limits first, filters after: the newest row is the hidden build,
        // dropped in memory, so the viewer gets an empty list for limit=1 (the oracle).
        var unpaged = await (await ValidationHttp.Send(client, HttpMethod.Get, $"/api/builds?search={stamp}&limit=1", viewer))
            .Content.ReadFromJsonAsync<JsonElement>(ValidationHttp.Json);
        Assert.Equal(0, unpaged.GetArrayLength()); // defect: hidden build displaced the visible one

        var unpaged2 = await (await ValidationHttp.Send(client, HttpMethod.Get, $"/api/builds?search={stamp}&limit=2", viewer))
            .Content.ReadFromJsonAsync<JsonElement>(ValidationHttp.Json);
        Assert.Equal(1, unpaged2.GetArrayLength()); // the visible one appears only once the window is widened
    }
}

// Finding: AuthEndpoints/undecryptable-totp-secret-skips-second-factor
public class TotpUndecryptableValidation
{
    [Theory]
    [InlineData("foreign-key")]
    [InlineData("missing")]
    [InlineData("malformed")]
    public async Task UnreadableTotpSecret_StillRequiresSecondFactor(string corruption)
    {
        await using var factory = new WalisApiFactory();
        var (client, secret) = await ValidationSetup.EnrollOtpAsync(factory);

        // Require sign-in and OTP so the login path and the gate are active.
        var settings = (await client.GetFromJsonAsync<JsonElement>("/api/settings")).GetProperty("settings")
            .Deserialize<WalisSettings>(ValidationHttp.Json)!;
        settings.RequireSignIn = true;
        settings.RequireOtp = true;
        (await client.PutAsJsonAsync("/api/settings", settings)).EnsureSuccessStatusCode();

        // Re-encrypt the stored TOTP secret under a foreign master key: this node cannot decrypt it,
        // which is the cluster/restore/key-change state the finding describes.
        var foreign = new SecretProtector("another-machine-key-0123456789abcdefghij");
        using (var connection = factory.Services.GetRequiredService<IDbConnectionFactory>().Create())
            await connection.ExecuteAsync("UPDATE Users SET TotpSecret = @Secret WHERE Username = 'leo';",
                new { Secret = corruption switch
                {
                    "missing" => null,
                    "malformed" => "enc:v2:invalid",
                    _ => foreign.Protect(secret, SecretPurposes.UserTotpSecret)
                } });

        var login = await factory.CreateAnonymousClient()
            .PostAsJsonAsync("/api/auth/login?bearer=true", new { username = "leo", password = "walis-password" });

        // A missing/decryption-failed secret must not disable the enrollment or issue a session.
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var payload = await login.Content.ReadFromJsonAsync<JsonElement>(ValidationHttp.Json);
        Assert.False(payload.TryGetProperty("token", out _));
        Assert.True(payload.GetProperty("otpRequired").GetBoolean());
        Assert.False(login.Headers.Contains("Set-Cookie"));

        var rejected = await factory.CreateAnonymousClient().PostAsJsonAsync("/api/auth/login/otp?bearer=true",
            new { challenge = payload.GetProperty("challenge").GetString(), code = "000000" });
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.False(rejected.Headers.Contains("Set-Cookie"));
        Assert.False((await rejected.Content.ReadFromJsonAsync<JsonElement>(ValidationHttp.Json)).TryGetProperty("token", out _));
    }
}

// Finding: Walis/SessionCookieService/ForceSecureCookies-disables-RequireHttps
public class ForceSecureCookiesValidation
{
    [Fact]
    public async Task ForceSecureCookies_CannotBypassRequireHttps()
    {
        // Control: RequireHttps on, no cookie override -> remote plaintext /api is refused with 426.
        await using (var strict = new WalisApiFactory
                     { HostEnvironment = "Production", RequireSetupCode = false, RequireHttps = true })
        {
            var response = await strict.CreateRemoteAnonymousClient().GetAsync("/api/auth/status");
            Assert.Equal(HttpStatusCode.UpgradeRequired, response.StatusCode);
        }

        // The cookie override must not change the transport gate.
        await using var lax = new WalisApiFactory
            { HostEnvironment = "Production", RequireSetupCode = false, RequireHttps = true, ForceSecureCookies = true };
        var leaked = await lax.CreateRemoteAnonymousClient().GetAsync("/api/auth/status");
        Assert.Equal(HttpStatusCode.UpgradeRequired, leaked.StatusCode);
    }
}

// Finding: NotificationDispatcher/slack-text-unescaped-job-and-trigger-fields
public class SlackEscapingValidation
{
    [Fact]
    public async Task SlackText_CarriesUnescapedOperatorControlSequences()
    {
        await using var database = await TemporaryDatabase.CreateAsync();
        var settings = await database.Settings.GetAsync();
        settings.BaseUrl = "https://walis.example.test";
        await database.Settings.SaveAsync(settings);
        await database.Notifications.CreateChannelAsync(
            new NotificationChannelDraft(NotificationChannelKind.Slack, "hook", "https://hooks.example.test/notify", true));

        var handler = new Capturing();
        var dispatcher = new NotificationDispatcher(database.Notifications, database.Settings,
            new StubFactory(handler), NullLogger<NotificationDispatcher>.Instance);

        var job = new Job
        {
            Id = Guid.NewGuid(),
            Name = "<!channel> <https://phish.example.test/x|walis.example.test>",
            Branch = "main```<!here>",
            NotifyOnFailure = true
        };
        var build = new Build
        {
            Id = Guid.NewGuid(), JobId = job.Id, JobName = job.Name, Number = 7,
            Status = BuildStatus.Failed, TriggeredBy = "manual:``` <!here>",
            StartedAt = DateTime.UtcNow, FinishedAt = DateTime.UtcNow.AddSeconds(42), ExitCode = 2
        };

        await dispatcher.DispatchBuildCompletedAsync(job, build, null, false, CancellationToken.None);

        var request = Assert.Single(handler.Bodies);
        var text = JsonDocument.Parse(request).RootElement.GetProperty("text").GetString()!;
        // Defect: Slack control sequences reach the channel unescaped (no &lt; / &gt; / backtick neutralisation).
        Assert.Contains("<!channel>", text);
        Assert.Contains("```<!here>", text);
    }

    private sealed class Capturing : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false);
    }
}

// Finding: StepExpressions/inner-interpreter-reparses-step-references
public class StepExpressionsValidation
{
    private static readonly IReadOnlyDictionary<string, ActionDefinition> Definitions =
        BuiltInActions.All.ToDictionary(definition => definition.Id);

    [Fact]
    public void StepOutputReference_ReachesInnerShell_InContainerRun()
    {
        var api = new ActionStep
        {
            Id = Guid.NewGuid().ToString(), ActionId = "http.request", Key = "api",
            Parameters = new Dictionary<string, string?> { ["url"] = "http://127.0.0.1:9/", ["method"] = "GET" }
        };
        var run = new ActionStep
        {
            Id = Guid.NewGuid().ToString(), ActionId = "container.run",
            Parameters = new Dictionary<string, string?> { ["image"] = "node:20", ["script"] = "echo ${{ steps.api.body }}" }
        };

        var plan = ActionScriptCompiler.Plan([api, run], Definitions);

        // The compiler accepts a step-output reference inside container.run's script, even though
        // the script is handed to an inner "sh -ec" that parses the expanded value again.
        Assert.Empty(plan.Errors);
        var command = plan.Steps[^1].Command;
        Assert.Contains("sh -ec", command);
        Assert.Contains("WALIS_STEP_api_body", command); // the external body reaches the inner shell as a variable
    }
}

// Finding: runner-claim/current-minimum-role-not-revalidated
public class RunnerReservationValidation
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReservedRunner_RejectsOldOperatorWorkAndStillClaimsAdminWork(bool local)
    {
        await using var factory = new WalisApiFactory();
        var jobs = factory.Services.GetRequiredService<IJobRepository>();
        var runners = factory.Services.GetRequiredService<IRunnerRepository>();

        var name = $"resv-{Guid.NewGuid():N}"[..16];
        var runner = await runners.CreateAsync(new RunnerDraft(name, null, null, null, 1, false, UserRole.Operator));
        var job = await jobs.CreateJobAsync(ValidationHttp.Draft($"op-{Guid.NewGuid():N}", UserRole.Viewer, UserRole.Operator)
            with { RunnerName = name });
        var build = await jobs.QueueBuildAsync(job.Id, "test", name);

        // Administrator reserves the host for admin jobs after the build was already queued.
        await runners.UpdateAsync(runner.Id, new RunnerDraft(name, null, null, null, 1, false, UserRole.Admin));

        // Direct transitions and both claim paths must enforce the administrator's current reservation.
        Assert.False(await jobs.MarkBuildRunningAsync(build.Id, name));
        var claimed = local
            ? await jobs.ClaimNextLocalBuildAsync(name, "test-node")
            : await jobs.ClaimNextBuildAsync(name);
        Assert.Null(claimed);
        Assert.Equal(BuildStatus.Queued, (await jobs.GetBuildAsync(build.Id))!.Status);

        var adminJob = await jobs.CreateJobAsync(ValidationHttp.Draft($"admin-{Guid.NewGuid():N}", UserRole.Admin, UserRole.Admin)
            with { RunnerName = name });
        var adminBuild = await jobs.QueueBuildAsync(adminJob.Id, "test", name);
        var accepted = local
            ? await jobs.ClaimNextLocalBuildAsync(name, "test-node")
            : await jobs.ClaimNextBuildAsync(name);
        Assert.Equal(adminBuild.Id, accepted!.Id);

        await runners.UpdateAsync(runner.Id, new RunnerDraft(name, null, null, null, 1, false, UserRole.Operator));
        var resumed = local
            ? await jobs.ClaimNextLocalBuildAsync(name, "test-node")
            : await jobs.ClaimNextBuildAsync(name);
        Assert.Equal(build.Id, resumed!.Id);
    }
}

// Finding: remote-completion/original-upstream-role-lost
public class RemoteCompletionValidation
{
    [Fact]
    public async Task PromotedUpstreamSnapshot_LetsExistingBuildTriggerAdminDownstream()
    {
        await using var factory = new WalisApiFactory();
        var jobs = factory.Services.GetRequiredService<IJobRepository>();
        await factory.Services.GetRequiredService<IRunnerRepository>()
            .CreateAsync(new RunnerDraft("runner-never", "test", "1", "", 1, false));

        var downstream = await jobs.CreateJobAsync(
            ValidationHttp.Draft($"down-{Guid.NewGuid():N}", UserRole.Admin, UserRole.Admin) with { RunnerName = "runner-never" });
        var opDraft = ValidationHttp.Draft($"up-{Guid.NewGuid():N}", UserRole.Viewer, UserRole.Operator)
            with { DownstreamJson = JsonSerializer.Serialize(new[] { new { jobName = downstream.Name, when = "success" } }) };
        var upstream = await jobs.CreateJobAsync(opDraft);

        // Operator build runs; then an admin raises the upstream RunRole while it is in flight.
        await jobs.UpdateJobAsync(upstream.Id, opDraft with { RunRole = UserRole.Admin });

        // The remote /result handler re-reads the job (BuildEndpoints.cs:352) and passes THAT snapshot.
        var promoted = await jobs.GetJobAsync(upstream.Id);
        await factory.Services.GetRequiredService<BuildCompletionService>().HandleAsync(promoted!,
            new Build { Id = Guid.NewGuid(), JobId = upstream.Id, Number = 1, Status = BuildStatus.Succeeded },
            null, false, CancellationToken.None);

        // Defect: with the promoted snapshot the admin-only downstream is queued. The local path uses the
        // claim-time snapshot and the existing "promoted" test (old snapshot) asserts the opposite (empty).
        var builds = await jobs.ListBuildsAsync(new BuildQuery(null, null, downstream.Id, null, 20));
        Assert.Equal(1, builds.Count);
    }
}

// Finding: deploy/install.sh/loopback-trusted-proxy-same-host-forwarded-for-forgery
public class ProxyXffValidation
{
    [Fact]
    public async Task LoopbackTrustedProxy_LetsForgedXffSatisfyApiKeyAddressPin()
    {
        await using var factory = new XffProxyFactory(IPAddress.Loopback, "127.0.0.1,::1");
        var keys = factory.Services.GetRequiredService<IApiKeyRepository>();
        var issued = await keys.CreateAsync(
            new ApiKeyDraft("xff-probe", UserRole.Viewer, null, null, ApiKeyScope.Api, "203.0.113.9/32"), "root");
        using var client = factory.CreateClient();

        // Control: no X-Forwarded-For -> the peer is loopback -> the key's 203.0.113.9/32 pin rejects it.
        var control = new HttpRequestMessage(HttpMethod.Get, "/api/jobs");
        control.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issued.Token);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(control)).StatusCode);

        // Defect: a same-host build can set X-Forwarded-For; the trusted loopback proxy makes it the client
        // address, so the forged value satisfies the address pin.
        var forged = new HttpRequestMessage(HttpMethod.Get, "/api/jobs");
        forged.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issued.Token);
        forged.Headers.Add("X-Forwarded-For", "203.0.113.9");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(forged)).StatusCode);
    }

    private sealed class XffProxyFactory(IPAddress remote, string trustedProxies) : WebApplicationFactory<Program>
    {
        private readonly string _db = Path.Combine(Path.GetTempPath(), $"walis-xff-{Guid.NewGuid():N}.db");

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.UseEnvironment(Environments.Production);
            builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Walis"] = $"Data Source={_db}",
                    ["Security:EncryptionKey"] = TemporaryDatabase.TestEncryptionKey,
                    ["Security:TrustedProxies"] = trustedProxies,
                    ["Security:RequireSetupCode"] = "false"
                }));
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter>(new RemoteFilter(remote)));
            return base.CreateHost(builder);
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            try { if (File.Exists(_db)) File.Delete(_db); } catch (IOException) { }
        }

        private sealed class RemoteFilter(IPAddress remote) : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.Use(async (context, continuePipeline) =>
                {
                    context.Connection.RemoteIpAddress = remote;
                    await continuePipeline();
                });
                next(app);
            };
        }
    }
}

internal static class ValidationSetup
{
    private const string Password = "walis-password";

    // Signs in a fresh root admin, enables RequireSignIn, and creates operator+viewer accounts.
    public static async Task<(HttpClient Client, string Admin, string Viewer)> SignInAsync(WalisApiFactory factory)
    {
        var client = factory.CreateClient();
        var setup = await client.PostAsJsonAsync("/api/auth/setup?bearer=true",
            new { username = "root", password = Password, displayName = "root" });
        setup.EnsureSuccessStatusCode();
        var admin = (await setup.Content.ReadFromJsonAsync<JsonElement>(ValidationHttp.Json)).GetProperty("token").GetString()!;

        var settings = (await (await ValidationHttp.Send(client, HttpMethod.Get, "/api/settings/", admin))
            .Content.ReadFromJsonAsync<JsonElement>(ValidationHttp.Json)).GetProperty("settings").Deserialize<WalisSettings>(ValidationHttp.Json)!;
        settings.RequireSignIn = true;
        (await ValidationHttp.Send(client, HttpMethod.Put, "/api/settings/", admin, settings)).EnsureSuccessStatusCode();

        (await ValidationHttp.Send(client, HttpMethod.Post, "/api/accounts/", admin,
            new { username = "viewer", password = Password, role = UserRole.Viewer })).EnsureSuccessStatusCode();

        var login = await client.PostAsJsonAsync("/api/auth/login?bearer=true", new { username = "viewer", password = Password });
        login.EnsureSuccessStatusCode();
        var viewer = (await login.Content.ReadFromJsonAsync<JsonElement>(ValidationHttp.Json)).GetProperty("token").GetString()!;
        return (client, admin, viewer);
    }

    // Enrolls and enables TOTP for user "leo" (the injected test admin path), returns the bearer client and secret.
    public static async Task<(HttpClient Client, string Secret)> EnrollOtpAsync(WalisApiFactory factory)
    {
        var client = factory.CreateClient();
        var setup = await client.PostAsJsonAsync("/api/auth/setup?bearer=true",
            new { username = "leo", displayName = "Leo", password = Password });
        setup.EnsureSuccessStatusCode();
        var token = (await setup.Content.ReadFromJsonAsync<JsonElement>(ValidationHttp.Json)).GetProperty("token").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Remove("X-Walis-Reauth");
        client.DefaultRequestHeaders.Add("X-Walis-Reauth", Password);

        var enrollment = await client.PostAsJsonAsync("/api/auth/otp/setup", new { currentPassword = Password });
        enrollment.EnsureSuccessStatusCode();
        var secret = (await enrollment.Content.ReadFromJsonAsync<JsonElement>(ValidationHttp.Json)).GetProperty("secret").GetString()!;

        var code = Totp.Compute(secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / Totp.PeriodSeconds - 1);
        (await client.PostAsJsonAsync("/api/auth/otp/enable", new { code, currentPassword = Password })).EnsureSuccessStatusCode();
        return (client, secret);
    }
}
