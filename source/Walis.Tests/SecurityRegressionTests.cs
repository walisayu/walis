using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Walis.Core.Database;
using Walis.Core.Models;
using Walis.Core.Repositories;
using Walis.Core.Security;
using Xunit;

namespace Walis.Tests;

public class OtpSecretRecoveryRegressionTests
{
    [Theory]
    [InlineData("foreign-key")]
    [InlineData("missing")]
    [InlineData("malformed")]
    public async Task UnreadableTotpSecret_StillRequiresSecondFactor(string corruption)
    {
        await using var factory = new WalisApiFactory();
        var (client, secret) = await SecurityRegressionSetup.EnrollOtpAsync(factory);

        // Require sign-in and OTP so the login path and the gate are active.
        var settings = (await client.GetFromJsonAsync<JsonElement>("/api/settings")).GetProperty("settings")
            .Deserialize<WalisSettings>(SecurityRegressionSetup.Json)!;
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
        var payload = await login.Content.ReadFromJsonAsync<JsonElement>(SecurityRegressionSetup.Json);
        Assert.False(payload.TryGetProperty("token", out _));
        Assert.True(payload.GetProperty("otpRequired").GetBoolean());
        Assert.False(login.Headers.Contains("Set-Cookie"));

        var rejected = await factory.CreateAnonymousClient().PostAsJsonAsync("/api/auth/login/otp?bearer=true",
            new { challenge = payload.GetProperty("challenge").GetString(), code = "000000" });
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.False(rejected.Headers.Contains("Set-Cookie"));
        Assert.False((await rejected.Content.ReadFromJsonAsync<JsonElement>(SecurityRegressionSetup.Json)).TryGetProperty("token", out _));
    }
}

public class HttpsCookiePolicyRegressionTests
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

public class RunnerReservationRegressionTests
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
        var job = await jobs.CreateJobAsync(SecurityRegressionSetup.Draft($"op-{Guid.NewGuid():N}", UserRole.Viewer, UserRole.Operator)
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

        var adminJob = await jobs.CreateJobAsync(SecurityRegressionSetup.Draft($"admin-{Guid.NewGuid():N}", UserRole.Admin, UserRole.Admin)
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

internal static class SecurityRegressionSetup
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static JobDraft Draft(string name, string viewRole, string runRole) => new(
        name, null, null, null, "main", null, null, "echo hi", 5, null,
        TriggerMode.Manual, null, false, false, ScriptModes.Source, null, null, null, viewRole, runRole);

    private const string Password = "walis-password";

// Enrolls and enables TOTP for user "leo" (the injected test admin path), returns the bearer client and secret.
    public static async Task<(HttpClient Client, string Secret)> EnrollOtpAsync(WalisApiFactory factory)
    {
        var client = factory.CreateClient();
        var setup = await client.PostAsJsonAsync("/api/auth/setup?bearer=true",
            new { username = "leo", displayName = "Leo", password = Password });
        setup.EnsureSuccessStatusCode();
        var token = (await setup.Content.ReadFromJsonAsync<JsonElement>(SecurityRegressionSetup.Json)).GetProperty("token").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Remove("X-Walis-Reauth");
        client.DefaultRequestHeaders.Add("X-Walis-Reauth", Password);

        var enrollment = await client.PostAsJsonAsync("/api/auth/otp/setup", new { currentPassword = Password });
        enrollment.EnsureSuccessStatusCode();
        var secret = (await enrollment.Content.ReadFromJsonAsync<JsonElement>(SecurityRegressionSetup.Json)).GetProperty("secret").GetString()!;

        var code = Totp.Compute(secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / Totp.PeriodSeconds - 1);
        (await client.PostAsJsonAsync("/api/auth/otp/enable", new { code, currentPassword = Password })).EnsureSuccessStatusCode();
        return (client, secret);
    }
}
