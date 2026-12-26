using System.Text;
using Aethra.Shared.Kernel.Security;
using FluentAssertions;
using Xunit;

namespace Aethra.Shared.Kernel.Tests;

public sealed class GitHttpAuthenticationTests
{
    private static readonly Dictionary<string, string> CleanEnvironment = [];

    private static string Basic(string userAndPassword)
        => "Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(userAndPassword));

    [Theory]
    // Token aparte (#81).
    [InlineData("https://github.com/acme/app.git", "ghp_1", "https://github.com/acme/app.git",
        "http.https://github.com/.extraHeader", "x-access-token:ghp_1")]
    [InlineData("https://gitlab.example.com:8443/acme/app.git", "t", "https://gitlab.example.com:8443/acme/app.git",
        "http.https://gitlab.example.com:8443/.extraHeader", "x-access-token:t")]
    // Credencial en la URL (#135): se decodifica, se quita y manda sobre el token.
    [InlineData("https://user:p%40ss%3A1@git.example.com:8443/acme/app.git", null, "https://git.example.com:8443/acme/app.git",
        "http.https://git.example.com:8443/.extraHeader", "user:p@ss:1")]
    [InlineData("https://user:pass@github.com/acme/app.git", "ghp_1", "https://github.com/acme/app.git",
        "http.https://github.com/.extraHeader", "user:pass")]
    [InlineData("http://user:pass@git.local/app.git", null, "http://git.local/app.git",
        "http.http://git.local/.extraHeader", "user:pass")]
    [InlineData("https://oauth2@gitlab.com/acme/app.git", "glpat", "https://gitlab.com/acme/app.git",
        "http.https://gitlab.com/.extraHeader", "oauth2:glpat")]
    public void Prepare_moves_the_credential_to_a_header_scoped_to_the_origin(
        string repoUrl, string? token, string expectedUrl, string expectedKey, string expectedCredential)
    {
        var (url, env) = GitHttpAuthentication.Prepare(repoUrl, token, CleanEnvironment);

        url.Should().Be(expectedUrl);
        env.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["GIT_CONFIG_COUNT"] = "2",
            ["GIT_CONFIG_KEY_0"] = expectedKey,
            ["GIT_CONFIG_VALUE_0"] = Basic(expectedCredential),
            ["GIT_CONFIG_KEY_1"] = "credential.helper",
            ["GIT_CONFIG_VALUE_1"] = "",
        });
    }

    [Fact]
    public void Prepare_keeps_a_lone_user_name_as_credential_username()
    {
        var (url, env) = GitHttpAuthentication.Prepare("https://bob@bitbucket.org/acme/app.git", null, CleanEnvironment);

        url.Should().Be("https://bitbucket.org/acme/app.git");
        env!["GIT_CONFIG_KEY_0"].Should().Be("credential.https://bitbucket.org/.username");
        env["GIT_CONFIG_VALUE_0"].Should().Be("bob");
    }

    [Theory]
    [InlineData("https://github.com/acme/app.git", null)]
    [InlineData("https://github.com/acme/app.git", "   ")]
    [InlineData("http://github.com/acme/app.git", "token")]
    [InlineData("git@github.com:acme/app.git", "token")]
    [InlineData("ssh://git@github.com/acme/app.git", "token")]
    [InlineData("file:///tmp/repo.git", "token")]
    public void Prepare_leaves_urls_without_http_credentials_alone(string repoUrl, string? token)
    {
        var (url, env) = GitHttpAuthentication.Prepare(repoUrl, token, CleanEnvironment);

        url.Should().Be(repoUrl);
        env.Should().BeNull();
    }

    [Fact]
    public void Prepare_appends_after_the_inherited_git_config()
    {
        var (_, env) = GitHttpAuthentication.Prepare("https://github.com/acme/app.git", "ghp_1",
            new Dictionary<string, string> { ["GIT_CONFIG_COUNT"] = "2" });

        env!.Keys.Should().BeEquivalentTo("GIT_CONFIG_COUNT", "GIT_CONFIG_KEY_2", "GIT_CONFIG_VALUE_2",
            "GIT_CONFIG_KEY_3", "GIT_CONFIG_VALUE_3");
        env["GIT_CONFIG_COUNT"].Should().Be("4");
    }

    [Theory]
    [InlineData("fatal: Authentication failed for 'https://github.com/acme/app.git/'", true)]
    [InlineData("fatal: could not read Username for 'https://github.com': terminal prompts disabled", true)]
    [InlineData("fatal: unable to access 'https://h/r/': The requested URL returned error: 403", true)]
    [InlineData("git@github.com: Permission denied (publickey).", true)]
    [InlineData("fatal: repository 'https://github.com/acme/app.git/' not found", false)]
    [InlineData("fatal: unable to access 'https://h/r/': The requested URL returned error: 500", false)]
    [InlineData("fatal: Remote branch nope not found in upstream origin", false)]
    [InlineData("fatal: could not create work tree dir 'x': Permission denied", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsAuthenticationFailure_recognizes_rejected_or_missing_credentials(string? stderr, bool expected)
        => GitHttpAuthentication.IsAuthenticationFailure(stderr).Should().Be(expected);
}
