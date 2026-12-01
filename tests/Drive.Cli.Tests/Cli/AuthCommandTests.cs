using Drive.Cli.Tests.Support;
using Drive.Client;
using Drive.Client.Storage;
using Drive.Contracts;
using Drive.Contracts.Errors;

namespace Drive.Cli.Tests.Cli;

public sealed class AuthCommandTests
{
    [Fact]
    public async Task Whoami_when_signed_out_exits_3_without_calling_the_api()
    {
        using var cli = new CliHarness(signedIn: false);

        var code = await cli.RunAsync("whoami");

        Assert.Equal(ExitCodes.NotSignedIn, code);
        Assert.Contains("Not signed in", cli.Console.StdErr);
        Assert.Empty(cli.Api.Calls);
        Assert.Empty(cli.Console.StdOut);
    }

    [Fact]
    public async Task Whoami_with_no_api_address_is_also_not_signed_in()
    {
        using var cli = new CliHarness(apiUrlInConfig: null);

        Assert.Equal(ExitCodes.NotSignedIn, await cli.RunAsync("whoami"));
    }

    [Fact]
    public async Task Whoami_prints_the_user_and_json_on_request()
    {
        using var cli = new CliHarness();

        Assert.Equal(0, await cli.RunAsync("whoami"));
        Assert.Contains("me@example.com (user)", cli.Console.StdOut);
        Assert.Contains("Device: test-mac", cli.Console.StdOut);

        using var json = new CliHarness();
        Assert.Equal(0, await json.RunAsync("whoami", "--json"));
        Assert.Contains("\"email\": \"me@example.com\"", json.Console.StdOut);
    }

    [Fact]
    public async Task An_unauthorized_answer_from_the_api_exits_3_with_a_hint()
    {
        using var cli = new CliHarness();
        cli.Api.FailEverythingWith = new DriveApiException(ApiProblem.For(ErrorCodes.Unauthorized, "The session ended."));

        var code = await cli.RunAsync("mount", "list");

        Assert.Equal(ExitCodes.NotSignedIn, code);
        Assert.Contains("drive login", cli.Console.StdErr);
    }

    [Fact]
    public async Task Login_registers_the_device_stores_tokens_and_remembers_the_api()
    {
        using var cli = new CliHarness(apiUrlInConfig: null, signedIn: false);
        cli.Console.WithSecrets("hunter2");

        var code = await cli.RunAsync("login", "--api", "http://localhost:5000/", "--email", "me@example.com");

        Assert.Equal(0, code);
        Assert.Equal(["LoginAsync", "RegisterDeviceAsync"], cli.Api.Calls);
        Assert.Null(cli.Api.LastLogin?.DeviceId);
        Assert.Equal("device-access", cli.Tokens.Load()?.AccessToken);

        var config = cli.Config.Load();
        Assert.Equal("http://localhost:5000", config.ApiUrl);
        Assert.NotNull(config.DeviceId);
        Assert.Equal("test-mac", config.DeviceName);
        Assert.Contains("Signed in as me@example.com", cli.Console.StdOut);

        // Registration ran against a throwaway store; only the final tokens reached the real one.
        Assert.NotSame(cli.Tokens, cli.ApiRequests[0].Store);
    }

    [Fact]
    public async Task Login_never_prints_the_password_or_the_tokens()
    {
        using var cli = new CliHarness(apiUrlInConfig: null, signedIn: false);
        cli.Console.WithSecrets("hunter2");

        await cli.RunAsync("login", "--api", "http://localhost:5000", "--email", "me@example.com");

        var everything = cli.Console.StdOut + cli.Console.StdErr;
        Assert.DoesNotContain("hunter2", everything);
        Assert.DoesNotContain("device-access", everything);
        Assert.DoesNotContain("device-refresh", everything);
    }

    [Fact]
    public async Task A_second_login_reuses_the_stored_device_and_skips_registration()
    {
        using var cli = new CliHarness(apiUrlInConfig: null, signedIn: false);
        cli.Console.WithSecrets("pw", "pw");
        await cli.RunAsync("login", "--api", "http://localhost:5000", "--email", "me@example.com");
        var device = cli.Config.Load().DeviceId;
        cli.Api.Calls.Clear();

        var code = await cli.RunAsync("login", "--email", "me@example.com");

        Assert.Equal(0, code);
        Assert.Equal(["LoginAsync"], cli.Api.Calls);
        Assert.Equal(device, cli.Api.LastLogin?.DeviceId);
    }

    [Fact]
    public async Task A_new_api_address_does_not_reuse_the_old_deployments_device_id()
    {
        using var cli = new CliHarness(apiUrlInConfig: null, signedIn: false);
        cli.Console.WithSecrets("pw", "pw");
        await cli.RunAsync("login", "--api", "http://localhost:5000", "--email", "me@example.com");
        cli.Api.Calls.Clear();

        await cli.RunAsync("login", "--api", "http://localhost:6000", "--email", "me@example.com");

        Assert.Null(cli.Api.LastLogin?.DeviceId);
        Assert.Contains("RegisterDeviceAsync", cli.Api.Calls);
    }

    [Fact]
    public async Task Login_falls_back_to_a_fresh_device_when_the_server_does_not_know_the_stored_one()
    {
        using var cli = new CliHarness(apiUrlInConfig: null, signedIn: false);
        cli.Console.WithSecrets("pw", "pw");
        await cli.RunAsync("login", "--api", "http://localhost:5000", "--email", "me@example.com");
        cli.Api.Calls.Clear();
        cli.Api.OnLogin = request => request.DeviceId is null
            ? Samples.Tokens("a", "r")
            : throw new DriveApiException(ApiProblem.For(ErrorCodes.NotFound));

        var code = await cli.RunAsync("login", "--email", "me@example.com");

        Assert.Equal(0, code);
        Assert.Equal(["LoginAsync", "LoginAsync", "RegisterDeviceAsync"], cli.Api.Calls);
    }

    [Fact]
    public async Task Login_with_wrong_credentials_exits_1_and_stores_nothing()
    {
        using var cli = new CliHarness(apiUrlInConfig: null, signedIn: false);
        cli.Console.WithSecrets("wrong");
        cli.Api.OnLogin = _ => throw new DriveApiException(ApiProblem.For(ErrorCodes.InvalidCredentials, "Email or password is wrong."));

        var code = await cli.RunAsync("login", "--api", "http://localhost:5000", "--email", "me@example.com");

        Assert.Equal(ExitCodes.Failure, code);
        Assert.Contains("invalid_credentials: Email or password is wrong.", cli.Console.StdErr);
        Assert.Null(cli.Tokens.Load());
        Assert.Null(cli.Config.Load().DeviceId);
    }

    [Fact]
    public async Task A_failed_registration_leaves_nothing_signed_in()
    {
        using var cli = new CliHarness(apiUrlInConfig: null, signedIn: false);
        cli.Console.WithSecrets("pw");
        cli.Api.OnRegister = _ => throw new DriveApiException(ApiProblem.For(ErrorCodes.LimitExceeded));

        var code = await cli.RunAsync("login", "--api", "http://localhost:5000", "--email", "me@example.com");

        Assert.Equal(ExitCodes.Failure, code);
        Assert.Null(cli.Tokens.Load());
    }

    [Fact]
    public async Task Login_without_email_or_terminal_is_a_usage_error()
    {
        using var cli = new CliHarness(signedIn: false);

        var code = await cli.RunAsync("login");

        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("--email is required", cli.Console.StdErr);
    }

    [Fact]
    public async Task Login_prompts_for_the_email_at_a_terminal()
    {
        using var cli = new CliHarness(signedIn: false);
        cli.Console.IsInputInteractive = true;
        cli.Console.WithPrompts("typed@example.com").WithSecrets("pw");

        var code = await cli.RunAsync("login");

        Assert.Equal(0, code);
        Assert.Equal("typed@example.com", cli.Api.LastLogin?.Email);
    }

    [Fact]
    public async Task Login_requires_an_api_address_from_somewhere()
    {
        using var cli = new CliHarness(apiUrlInConfig: null, signedIn: false);

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("login", "--email", "a@b.c"));
        Assert.Contains("--api", cli.Console.StdErr);
    }

    [Theory]
    [InlineData("http://drive.example.com")]
    [InlineData("ftp://drive.example.com")]
    [InlineData("not a url")]
    [InlineData("https://drive.example.com/v1")]
    [InlineData("https://drive.example.com/?x=1")]
    public async Task Login_refuses_addresses_that_would_send_credentials_somewhere_unsafe_or_wrong(string api)
    {
        using var cli = new CliHarness(apiUrlInConfig: null, signedIn: false);
        cli.Console.WithSecrets("pw");

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("login", "--api", api, "--email", "a@b.c"));
        Assert.Empty(cli.Api.Calls);
    }

    [Fact]
    public async Task Login_reads_the_api_address_from_the_environment_when_not_given()
    {
        using var cli = new CliHarness(apiUrlInConfig: null, signedIn: false);
        cli.Environment["DRIVE_API_URL"] = "https://drive.example.com";
        cli.Environment["DRIVE_DEVICE_NAME"] = "ci-box";
        cli.Console.WithSecrets("pw");

        Assert.Equal(0, await cli.RunAsync("login", "--email", "a@b.c"));
        Assert.Equal("https://drive.example.com/", cli.ApiRequests[0].Address.ToString());
        Assert.Equal("ci-box", cli.Config.Load().DeviceName);
    }

    [Fact]
    public async Task Logout_revokes_on_the_server_and_clears_the_tokens_but_keeps_the_device()
    {
        using var cli = new CliHarness();
        cli.Config.Save(new DriveConfig("http://localhost:5000", DeviceId.New(), "test-mac"));

        var code = await cli.RunAsync("logout");

        Assert.Equal(0, code);
        Assert.Equal(["LogoutAsync"], cli.Api.Calls);
        Assert.Null(cli.Tokens.Load());
        Assert.NotNull(cli.Config.Load().DeviceId);
        Assert.Contains("Signed out.", cli.Console.StdOut);
    }

    [Fact]
    public async Task Logout_still_clears_local_tokens_when_the_server_cannot_be_reached_and_says_so()
    {
        using var cli = new CliHarness();
        cli.Api.FailLogoutWith = new DriveConnectionException("Cannot reach the API: refused");

        var code = await cli.RunAsync("logout");

        Assert.Equal(0, code);
        Assert.Null(cli.Tokens.Load());
        Assert.Contains("warning:", cli.Console.StdErr);
        Assert.Contains("refused", cli.Console.StdErr);
    }

    [Fact]
    public async Task Logout_when_signed_out_is_not_an_error()
    {
        using var cli = new CliHarness(signedIn: false);

        Assert.Equal(0, await cli.RunAsync("logout"));
        Assert.Empty(cli.Api.Calls);
    }

    [Fact]
    public async Task A_connection_failure_exits_1_with_the_message()
    {
        using var cli = new CliHarness();
        cli.Api.FailEverythingWith = new DriveConnectionException("Cannot reach the API: refused");

        Assert.Equal(ExitCodes.Failure, await cli.RunAsync("mount", "list"));
        Assert.Contains("Cannot reach the API", cli.Console.StdErr);
    }

    [Fact]
    public async Task A_client_too_old_answer_says_which_version_to_update_to()
    {
        using var cli = new CliHarness();
        cli.Api.FailEverythingWith = new DriveApiException(
            ApiProblem.For(ErrorCodes.ClientTooOld) with { MinimumClientVersion = "1.2.0" });

        Assert.Equal(ExitCodes.Failure, await cli.RunAsync("mount", "list"));
        Assert.Contains("1.2.0", cli.Console.StdErr);
    }

    [Fact]
    public async Task Admin_user_add_prompts_twice_at_a_terminal_and_sends_the_password()
    {
        using var cli = new CliHarness();
        cli.Console.IsInputInteractive = true;
        cli.Console.WithSecrets("s3cret", "s3cret");

        Assert.Equal(0, await cli.RunAsync("admin", "user", "add", "new@example.com", "--admin"));

        Assert.Equal("new@example.com", cli.Api.LastCreateUser?.Email);
        Assert.Equal("s3cret", cli.Api.LastCreateUser?.Password);
        Assert.True(cli.Api.LastCreateUser?.IsAdmin);
        Assert.DoesNotContain("s3cret", cli.Console.StdOut + cli.Console.StdErr);
    }

    [Fact]
    public async Task Admin_user_add_rejects_mismatched_passwords()
    {
        using var cli = new CliHarness();
        cli.Console.IsInputInteractive = true;
        cli.Console.WithSecrets("one", "two");

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("admin", "user", "add", "new@example.com"));
        Assert.Empty(cli.Api.Calls);
    }

    [Fact]
    public async Task Admin_user_add_reads_one_password_line_from_piped_input()
    {
        using var cli = new CliHarness();
        cli.Console.WithSecrets("piped");

        Assert.Equal(0, await cli.RunAsync("admin", "user", "add", "new@example.com"));
        Assert.Equal("piped", cli.Api.LastCreateUser?.Password);
        Assert.False(cli.Api.LastCreateUser?.IsAdmin);
    }
}
