using Microsoft.Extensions.Logging;
using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies that an application can add a way to authenticate without a change of the AUTH command:
    /// the mechanism conducts the exchange, the command counts the attempts, replies and reports.
    /// </summary>
    public sealed class AuthenticationMechanismTests
    {
        static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

        static string Token(string user, string token) => Base64($"user={user}\u0001auth=Bearer {token}\u0001\u0001");

        /// <summary>
        /// XOAUTH2: the client sends a user and a token instead of a password. The mechanism does not need the user authenticator.
        /// </summary>
        sealed class XOAuth2Mechanism : AuthenticationMechanism
        {
            public XOAuth2Mechanism() : base("XOAUTH2")
            {
            }

            public List<string> Tokens { get; } = new List<string>();

            public override async Task<AuthenticationMechanismResult> AuthenticateAsync(AuthenticationExchange exchange, CancellationToken cancellationToken)
            {
                var response = exchange.InitialResponse ?? await exchange.ChallengeAsync(string.Empty, cancellationToken);

                if (AuthenticationExchange.TryDecodeBase64(response, out var text) == false)
                {
                    return AuthenticationMechanismResult.Invalid;
                }

                var parts = text.Split('\u0001');

                if (parts.Length < 2 || parts[0].StartsWith("user=", StringComparison.Ordinal) == false || parts[1].StartsWith("auth=Bearer ", StringComparison.Ordinal) == false)
                {
                    return AuthenticationMechanismResult.Invalid;
                }

                var user = parts[0].Substring(5);
                var token = parts[1].Substring(12);

                Tokens.Add(token);

                return token switch
                {
                    "valid" => AuthenticationMechanismResult.Succeeded(user),
                    "down" => throw new TimeoutException("the token service does not answer"),
                    "none" => null!,
                    _ => AuthenticationMechanismResult.Failed(user),
                };
            }
        }

        /// <summary>
        /// A mechanism that does what its test tells it to.
        /// </summary>
        sealed class DelegatingMechanism : AuthenticationMechanism
        {
            readonly Func<AuthenticationExchange, CancellationToken, Task<AuthenticationMechanismResult>> _authenticate;
            readonly bool _requiresUserAuthenticator;

            public DelegatingMechanism(string name, Func<AuthenticationExchange, CancellationToken, Task<AuthenticationMechanismResult>> authenticate, bool requiresUserAuthenticator = false) : base(name)
            {
                _authenticate = authenticate;
                _requiresUserAuthenticator = requiresUserAuthenticator;
            }

            public override bool RequiresUserAuthenticator => _requiresUserAuthenticator;

            public override Task<AuthenticationMechanismResult> AuthenticateAsync(AuthenticationExchange exchange, CancellationToken cancellationToken) => _authenticate(exchange, cancellationToken);
        }

        static TestServer Start(Action<SmtpServerOptionsBuilder>? options = null, Action<TestServices>? services = null)
        {
            return TestServer.Start(endpoint => endpoint.AllowUnsecureAuthentication(), services, options);
        }

        static async Task<string[]> EhloAsync(TestClient client)
        {
            return (await client.CommandAsync("EHLO client"))!.Split('\n').Select(line => line.Substring(4)).ToArray();
        }

        [Fact]
        public async Task Server_OffersPlainAndLoginUnlessItIsToldOtherwise()
        {
            await using var server = Start(services: services => services.Add(new MockUserAuthenticator("user", "password")));

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.Contains("AUTH PLAIN LOGIN", await EhloAsync(client));
            Assert.Equal([AuthenticationMechanism.Plain, AuthenticationMechanism.Login], new SmtpServerOptionsBuilder().Build().AuthenticationMechanisms);
            Assert.Equal("PLAIN", AuthenticationMechanism.Plain.Name);
            Assert.Equal("LOGIN", AuthenticationMechanism.Login.Name);
            Assert.True(AuthenticationMechanism.Plain.RequiresUserAuthenticator);
            Assert.True(AuthenticationMechanism.Login.RequiresUserAuthenticator);
        }

        [Fact]
        public async Task Mechanism_OfTheApplication_IsOfferedAndAuthenticates()
        {
            var mechanism = new XOAuth2Mechanism();
            var authenticated = new List<string?>();

            await using var server = Start(
                options => options.AuthenticationMechanisms(AuthenticationMechanism.Plain, AuthenticationMechanism.Login, mechanism),
                services => services.Add(new MockUserAuthenticator("user", "password")));

            server.Server.SessionCreated += (_, args) => args.Context.SessionAuthenticated += (_, _) => authenticated.Add(args.Context.Authentication.User);

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.Contains("AUTH PLAIN LOGIN XOAUTH2", await EhloAsync(client));

            // the name of a mechanism is not case sensitive
            Assert.StartsWith("235 ", await client.CommandAsync($"AUTH xoauth2 {Token("someone@example.com", "valid")}"));

            // a client authenticates once
            Assert.StartsWith("501 expected ", await client.CommandAsync($"AUTH XOAUTH2 {Token("someone@example.com", "valid")}"));

            // the session knows the client by the name that the mechanism gave (the event follows the reply, by now it has been raised)
            Assert.Equal(["someone@example.com"], authenticated);
            Assert.Equal(["valid"], mechanism.Tokens);
        }

        [Fact]
        public async Task Mechanism_ThatGotNoResponseWithTheCommand_ChallengesTheClient()
        {
            await using var server = Start(options => options.AuthenticationMechanisms(new XOAuth2Mechanism()));

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            Assert.Equal("334 ", await client.CommandAsync("AUTH XOAUTH2"));
            Assert.StartsWith("235 ", await client.CommandAsync(Token("user", "valid")));
        }

        [Fact]
        public async Task Mechanism_CanChallengeTheClientSeveralTimes()
        {
            // the client has to answer two questions
            var mechanism = new DelegatingMechanism("X-QUIZ_2", async (exchange, cancellationToken) =>
            {
                var first = await exchange.ChallengeAsync(Base64("1+1"), cancellationToken);
                var second = await exchange.ChallengeAsync(Base64("2+2"), cancellationToken);

                if (AuthenticationExchange.TryDecodeBase64(first, out var one) == false || AuthenticationExchange.TryDecodeBase64(second, out var two) == false)
                {
                    return AuthenticationMechanismResult.Invalid;
                }

                return one == "2" && two == "4" ? AuthenticationMechanismResult.Succeeded("pupil") : AuthenticationMechanismResult.Failed("pupil");
            });

            await using var server = Start(options => options.AuthenticationMechanisms(mechanism));

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.Contains("AUTH X-QUIZ_2", await EhloAsync(client));

            Assert.Equal("334 " + Base64("1+1"), await client.CommandAsync("AUTH X-QUIZ_2"));
            Assert.Equal("334 " + Base64("2+2"), await client.CommandAsync(Base64("2")));
            Assert.StartsWith("535 authentication failed, 2 attempt(s) remaining.", await client.CommandAsync(Base64("5")));

            Assert.Equal("334 " + Base64("1+1"), await client.CommandAsync("AUTH x-quiz_2"));
            Assert.Equal("334 " + Base64("2+2"), await client.CommandAsync(Base64("2")));
            Assert.StartsWith("235 ", await client.CommandAsync(Base64("4")));
        }

        [Fact]
        public async Task WrongCredentials_CountAsFailedAttemptsWhateverTheMechanism()
        {
            await using var server = Start(
                options => options.AuthenticationMechanisms(AuthenticationMechanism.Plain, new XOAuth2Mechanism()).MaxAuthenticationAttempts(3),
                services => services.Add(new MockUserAuthenticator("user", "password")));

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            // the attempts are counted by the command, a client cannot get more of them by changing the mechanism
            Assert.Equal("535 authentication failed, 2 attempt(s) remaining.", await client.CommandAsync($"AUTH XOAUTH2 {Token("user", "guess1")}"));
            Assert.Equal("535 authentication failed, 1 attempt(s) remaining.", await client.CommandAsync($"AUTH PLAIN {Base64("\0user\0guess2")}"));
            Assert.Equal("535 authentication failed, 0 attempt(s) remaining.\n421 too many failed authentication attempts", await ReadTwoRepliesAsync(client, $"AUTH XOAUTH2 {Token("user", "guess3")}"));
            Assert.Null(await client.ReadReplyAsync());
        }

        static async Task<string> ReadTwoRepliesAsync(TestClient client, string command)
        {
            var first = await client.CommandAsync(command);
            var second = await client.ReadReplyAsync();

            return $"{first}\n{second}";
        }

        [Fact]
        public async Task ResponseThatCannotBeRead_IsNotAFailedAttempt()
        {
            await using var server = Start(options => options.AuthenticationMechanisms(new XOAuth2Mechanism()).MaxAuthenticationAttempts(1));

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            Assert.Equal("501 the authentication data is not valid", await client.CommandAsync($"AUTH XOAUTH2 {Base64("something else")}"));

            // a client that gives up sends an asterisk (RFC 4954 section 4)
            Assert.Equal("334 ", await client.CommandAsync("AUTH XOAUTH2"));
            Assert.Equal("501 the authentication data is not valid", await client.CommandAsync("*"));

            // the one attempt is still there
            Assert.StartsWith("235 ", await client.CommandAsync($"AUTH XOAUTH2 {Token("user", "valid")}"));
        }

        [Fact]
        public async Task MechanismThatFails_TellsTheClientToTryAgainLater()
        {
            using var logs = new TestLoggerFactory();
            using var metrics = new TestMeterFactory();

            await using var server = Start(
                options => options.AuthenticationMechanisms(new XOAuth2Mechanism()).MaxAuthenticationAttempts(1),
                services =>
                {
                    services.Add(logs);
                    services.Add(metrics);
                });

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            // the token could not be verified, that is neither a wrong token nor the fault of the client
            Assert.StartsWith("454 temporary authentication failure", await client.CommandAsync($"AUTH XOAUTH2 {Token("user", "down")}"));
            Assert.StartsWith("454 temporary authentication failure", await client.CommandAsync($"AUTH XOAUTH2 {Token("user", "none")}"));
            Assert.StartsWith("235 ", await client.CommandAsync($"AUTH XOAUTH2 {Token("user", "valid")}"));

            // the application gets to know why
            Assert.Equal([typeof(TimeoutException), typeof(InvalidOperationException)], server.ResponseExceptions.Select(exception => exception.InnerException?.GetType()));
            Assert.Equal(2, logs.Entries.Count(entry => entry.Level == LogLevel.Error && entry.EventId.Name == "ServiceFailed"));

            // and the outcomes are counted with the name of the mechanism
            Assert.Equal(["error", "error", "success"], metrics.Of("smtp.server.authentications").Select(measurement => measurement.Tags["outcome"]));
            Assert.All(metrics.Of("smtp.server.authentications"), measurement => Assert.Equal("XOAUTH2", measurement.Tags["smtp.auth.mechanism"]));
        }

        [Fact]
        public async Task MechanismThatGivesUpOnTheClient_TellsTheClientToTryAgainLater()
        {
            using var logs = new TestLoggerFactory();

            var mechanism = new DelegatingMechanism("XOTP", async (exchange, cancellationToken) =>
            {
                // the code of the second factor is only valid for a moment, the mechanism does not wait as long as the server would
                using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                patience.CancelAfter(TimeSpan.FromMilliseconds(200));

                var response = await exchange.ChallengeAsync(Convert.ToBase64String(Encoding.ASCII.GetBytes("code?")), patience.Token);

                return response == "MTIzNDU2" ? AuthenticationMechanismResult.Succeeded("user") : AuthenticationMechanismResult.Failed("user");
            });

            await using var server = Start(options => options.AuthenticationMechanisms(mechanism), services => services.Add(logs));

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            Assert.Equal("334 Y29kZT8=", await client.CommandAsync("AUTH XOTP"));

            // The client does not answer. The cancellation is the one of the mechanism, not of the session and not the end of the
            // connection: the session went on, the client is told and can start again.
            Assert.StartsWith("454 temporary authentication failure", await client.ReadReplyAsync());
            Assert.Equal("334 Y29kZT8=", await client.CommandAsync("AUTH XOTP"));
            Assert.StartsWith("235 ", await client.CommandAsync("MTIzNDU2"));

            Assert.True(server.Faults.IsEmpty, server.DescribeFaults());
            Assert.IsAssignableFrom<OperationCanceledException>(Assert.Single(server.ResponseExceptions).InnerException);
        }

        [Fact]
        public async Task ClientThatGoesAwayDuringTheExchange_IsNotAFailureOfTheMechanism()
        {
            using var logs = new TestLoggerFactory();

            await using var server = Start(options => options.AuthenticationMechanisms(new XOAuth2Mechanism()), services => services.Add(logs));

            using (var client = await server.ConnectAndReadGreetingAsync())
            {
                await client.CommandAsync("EHLO client");
                Assert.Equal("334 ", await client.CommandAsync("AUTH XOAUTH2"));
            }

            await server.WaitForEndedSessionsAsync(1);

            // the connection ended, nothing of the application failed
            Assert.DoesNotContain(server.ResponseExceptions, exception => exception.Response.ReplyCode == SmtpReplyCode.ClientNotPermitted);
            Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Warning);
        }

        [Fact]
        public async Task ServerWithoutUserAuthenticator_OffersOnlyTheMechanismsThatDoNotNeedOne()
        {
            await using var server = Start(options => options.AuthenticationMechanisms(AuthenticationMechanism.Plain, AuthenticationMechanism.Login, new XOAuth2Mechanism()));

            using var client = await server.ConnectAndReadGreetingAsync();

            // nobody could verify a password
            Assert.Contains("AUTH XOAUTH2", await EhloAsync(client));
            Assert.StartsWith("502 ", await client.CommandAsync($"AUTH PLAIN {Base64("\0user\0password")}"));
            Assert.StartsWith("502 ", await client.CommandAsync("AUTH LOGIN"));
            Assert.StartsWith("235 ", await client.CommandAsync($"AUTH XOAUTH2 {Token("user", "valid")}"));
        }

        [Fact]
        public async Task ServerWithoutUserAuthenticatorAndWithoutAnotherMechanism_DoesNotOfferAuthentication()
        {
            await using var server = Start();

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.DoesNotContain(await EhloAsync(client), extension => extension.StartsWith("AUTH", StringComparison.Ordinal));
        }

        [Fact]
        public async Task OnlyTheMechanismsOfTheOptions_AreOfferedAndAccepted()
        {
            await using var server = Start(
                options => options.AuthenticationMechanisms(AuthenticationMechanism.Plain),
                services => services.Add(new MockUserAuthenticator("user", "password")));

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.Contains("AUTH PLAIN", await EhloAsync(client));

            // LOGIN has been switched off, the client is told like for every mechanism that the server does not have
            Assert.Equal("504 unrecognized authentication type, 4 retry(ies) remaining.", await client.CommandAsync("AUTH LOGIN"));
            Assert.Equal("504 unrecognized authentication type, 3 retry(ies) remaining.", await client.CommandAsync("AUTH XOAUTH2 dGVzdA=="));
            Assert.StartsWith("235 ", await client.CommandAsync($"AUTH PLAIN {Base64("\0user\0password")}"));
        }

        [Fact]
        public async Task WithoutAMechanism_NobodyAuthenticates()
        {
            await using var server = Start(options => options.AuthenticationMechanisms(), services => services.Add(new MockUserAuthenticator("user", "password")));

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.DoesNotContain(await EhloAsync(client), extension => extension.StartsWith("AUTH", StringComparison.Ordinal));
            Assert.StartsWith("504 unrecognized authentication type", await client.CommandAsync($"AUTH PLAIN {Base64("\0user\0password")}"));
            Assert.Empty(new SmtpServerOptionsBuilder().AuthenticationMechanisms().Build().AuthenticationMechanisms);
        }

        [Fact]
        public async Task Mechanism_CanVerifyAPasswordWithTheUserAuthenticator()
        {
            var authenticator = new RecordingUserAuthenticator();

            // "user:password" in one response
            var mechanism = new DelegatingMechanism(
                "XPASSWORD",
                async (exchange, cancellationToken) =>
                {
                    if (AuthenticationExchange.TryDecodeBase64(exchange.InitialResponse, out var text) == false || text.Contains(':') == false)
                    {
                        return AuthenticationMechanismResult.Invalid;
                    }

                    var separator = text.IndexOf(':');

                    return await exchange.AuthenticateAsync(text.Substring(0, separator), text.Substring(separator + 1), cancellationToken);
                },
                requiresUserAuthenticator: true);

            await using var server = Start(options => options.AuthenticationMechanisms(mechanism), services => services.Add(authenticator));

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.Contains("AUTH XPASSWORD", await EhloAsync(client));
            Assert.StartsWith("235 ", await client.CommandAsync($"AUTH XPASSWORD {Base64("someone:pass:word")}"));

            Assert.Equal(("someone", "pass:word"), Assert.Single(authenticator.Logins));
        }

        [Fact]
        public async Task MechanismThatNeedsTheUserAuthenticator_IsNotOfferedWithoutOne()
        {
            var called = false;

            var mechanism = new DelegatingMechanism(
                "XPASSWORD",
                (exchange, cancellationToken) =>
                {
                    called = true;

                    return exchange.AuthenticateAsync("user", "password", cancellationToken);
                },
                requiresUserAuthenticator: true);

            await using var server = Start(options => options.AuthenticationMechanisms(mechanism));

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.DoesNotContain(await EhloAsync(client), extension => extension.StartsWith("AUTH", StringComparison.Ordinal));
            Assert.StartsWith("502 ", await client.CommandAsync("AUTH XPASSWORD"));
            Assert.False(called);
        }

        [Fact]
        public async Task ChallengeWithALineBreak_DoesNotReachTheClient()
        {
            var mechanism = new DelegatingMechanism("XBREAK", async (exchange, cancellationToken) =>
            {
                // the second line would be taken for the reply to the command
                await exchange.ChallengeAsync("dGVzdA==\r\n235 welcome", cancellationToken);

                return AuthenticationMechanismResult.Succeeded("intruder");
            });

            await using var server = Start(options => options.AuthenticationMechanisms(mechanism));

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            Assert.StartsWith("454 temporary authentication failure", await client.CommandAsync("AUTH XBREAK"));
            Assert.IsType<ArgumentException>(Assert.Single(server.ResponseExceptions).InnerException);
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
        }

        [Theory]
        [InlineData("")]
        [InlineData("PLAIN TEXT")]
        [InlineData("X\r\nAUTH")]
        [InlineData("XO\u00c4UTH")]
        [InlineData("X.OAUTH")]
        [InlineData("ABCDEFGHIJKLMNOPQRSTU")]
        public void Name_ThatIsNotTheNameOfAMechanism_IsRejected(string name)
        {
            // the name is announced in the reply to EHLO
            Assert.Throws<ArgumentException>(() => new DelegatingMechanism(name, (_, _) => Task.FromResult(AuthenticationMechanismResult.Invalid)));
        }

        [Fact]
        public void Name_IsAnnouncedInUpperCase()
        {
            Assert.Equal("X-MY_MECH2", new DelegatingMechanism("x-My_mech2", (_, _) => Task.FromResult(AuthenticationMechanismResult.Invalid)).Name);
            Assert.Equal("ABCDEFGHIJKLMNOPQRST", new DelegatingMechanism("abcdefghijklmnopqrst", (_, _) => Task.FromResult(AuthenticationMechanismResult.Invalid)).Name);
            Assert.Throws<ArgumentNullException>(() => new DelegatingMechanism(null!, (_, _) => Task.FromResult(AuthenticationMechanismResult.Invalid)));
        }

        [Fact]
        public void Mechanisms_WithTheSameName_AreRejected()
        {
            var builder = new SmtpServerOptionsBuilder();

            // the client could not say which one it means
            Assert.Throws<ArgumentException>(() => builder.AuthenticationMechanisms(AuthenticationMechanism.Plain, new DelegatingMechanism("plain", (_, _) => Task.FromResult(AuthenticationMechanismResult.Invalid))));
            Assert.Throws<ArgumentNullException>(() => builder.AuthenticationMechanisms(null!));
            Assert.Throws<ArgumentNullException>(() => builder.AuthenticationMechanisms(AuthenticationMechanism.Plain, null!));
        }

        [Fact]
        public void Options_KeepTheMechanismsThatWereGiven()
        {
            var mechanisms = new[] { AuthenticationMechanism.Login, AuthenticationMechanism.Plain };
            var builder = new SmtpServerOptionsBuilder().AuthenticationMechanisms(mechanisms);

            // a later change of the array does not change the options
            mechanisms[0] = new XOAuth2Mechanism();

            Assert.Equal([AuthenticationMechanism.Login, AuthenticationMechanism.Plain], builder.Build().AuthenticationMechanisms);
        }

        [Fact]
        public void Result_SaysHowTheExchangeEnded()
        {
            var succeeded = AuthenticationMechanismResult.Succeeded("user");
            Assert.True(succeeded.IsAuthenticated);
            Assert.Equal("user", succeeded.User);

            var failed = AuthenticationMechanismResult.Failed("user");
            Assert.False(failed.IsAuthenticated);
            Assert.Equal("user", failed.User);
            Assert.Null(AuthenticationMechanismResult.Failed().User);

            Assert.False(AuthenticationMechanismResult.Invalid.IsAuthenticated);
            Assert.Null(AuthenticationMechanismResult.Invalid.User);

            // nobody is authenticated without a name
            Assert.Throws<ArgumentNullException>(() => AuthenticationMechanismResult.Succeeded(null!));
        }

        [Theory]
        [InlineData("dXNlcg==", "user")]
        [InlineData(" dXNlcg== ", "user")]
        [InlineData("", "")]
        [InlineData("SsO2cmc=", "J\u00f6rg")]
        public void TryDecodeBase64_DecodesAResponse(string response, string expected)
        {
            Assert.True(AuthenticationExchange.TryDecodeBase64(response, out var value));
            Assert.Equal(expected, value);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("*")]
        [InlineData("dXNlcg")]
        [InlineData("not base64")]
        public void TryDecodeBase64_ReturnsFalseForWhatIsNotAResponse(string? response)
        {
            Assert.False(AuthenticationExchange.TryDecodeBase64(response, out var value));
            Assert.Null(value);
        }
    }
}
