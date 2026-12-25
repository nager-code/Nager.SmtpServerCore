using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies what the server takes for the response of a client in an authentication exchange, and for the name of a user.
    /// </summary>
    public sealed class AuthenticationResponseTests
    {
        static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

        sealed class RecordingMechanism : AuthenticationMechanism
        {
            public RecordingMechanism(string name) : base(name)
            {
            }

            public List<string?> InitialResponses { get; } = new List<string?>();

            public override Task<AuthenticationMechanismResult> AuthenticateAsync(AuthenticationExchange exchange, CancellationToken cancellationToken)
            {
                InitialResponses.Add(exchange.InitialResponse);

                return Task.FromResult(AuthenticationMechanismResult.Succeeded("the-client-of-this-address"));
            }
        }

        static TestServer Start(Action<TestServices>? services = null, Action<SmtpServerOptionsBuilder>? options = null)
        {
            return TestServer.Start(endpoint => endpoint.AllowUnsecureAuthentication(), services, options);
        }

        [Fact]
        public async Task EmptyInitialResponse_ReachesTheMechanism()
        {
            // EXTERNAL (RFC 4422, appendix A): the client has nothing to send, and says so with "=" to not be asked
            var mechanism = new RecordingMechanism("EXTERNAL");

            await using var server = Start(options: options => options.AuthenticationMechanisms(mechanism));
            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            Assert.StartsWith("235 ", await client.CommandAsync("AUTH EXTERNAL ="));
            Assert.Equal(["="], mechanism.InitialResponses);

            Assert.True(AuthenticationExchange.TryDecodeBase64("=", out var decoded));
            Assert.Equal(string.Empty, decoded);
        }

        [Theory]
        [InlineData("AUTH EXTERNAL = ")]
        [InlineData("AUTH EXTERNAL\t=\t")]
        [InlineData("auth external =")]
        public async Task EmptyInitialResponse_CanBeFollowedByWhiteSpaceOnly(string command)
        {
            var mechanism = new RecordingMechanism("EXTERNAL");

            await using var server = Start(options: options => options.AuthenticationMechanisms(mechanism));
            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            Assert.StartsWith("235 ", await client.CommandAsync(command));
            Assert.Equal(["="], mechanism.InitialResponses);
        }

        [Theory]
        [InlineData("AUTH EXTERNAL ==")]
        [InlineData("AUTH EXTERNAL = =")]
        [InlineData("AUTH EXTERNAL =A")]
        [InlineData("AUTH EXTERNAL = AAAA")]
        [InlineData("AUTH EXTERNAL *")]
        public async Task WhatIsNeitherAResponseNorTheEmptyOne_IsASyntaxError(string command)
        {
            var mechanism = new RecordingMechanism("EXTERNAL");

            await using var server = Start(options: options => options.AuthenticationMechanisms(mechanism));
            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            Assert.StartsWith("501 syntax error", await client.CommandAsync(command));
            Assert.Empty(mechanism.InitialResponses);
        }

        [Fact]
        public async Task EmptyInitialResponse_IsNoCredentialForPlain()
        {
            var authenticator = new RecordingUserAuthenticator();

            await using var server = Start(services => services.Add(authenticator));
            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            // not a failed attempt: the client did not name a user
            Assert.StartsWith("501 the authentication data is not valid", await client.CommandAsync("AUTH PLAIN ="));
            Assert.Empty(authenticator.Logins);
        }

        [Theory]
        [InlineData("dXNl\ncg==")]
        [InlineData("dXNl\rcg==")]
        [InlineData("dXNl cg==")]
        [InlineData("dXNl\tcg==")]
        [InlineData("dXNl\0cg==")]
        [InlineData("dXNlcg==\r")]
        public async Task ResponseWithWhiteSpaceOrAControlCharacterInside_IsNotAResponse(string response)
        {
            var authenticator = new RecordingUserAuthenticator();

            await using var server = Start(services => services.Add(authenticator));
            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            Assert.StartsWith("334 ", await client.CommandAsync("AUTH LOGIN"));

            // the decoder skipped the white space, the server read "user" and asked for the password
            Assert.StartsWith("501 the authentication data is not valid", await client.CommandAsync(response));
            Assert.Empty(authenticator.Logins);

            // the session goes on
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
        }

        [Theory]
        [InlineData("admin\0@evil.example")]
        [InlineData("admin\r\nX-Injected: 1")]
        [InlineData("admin\n")]
        [InlineData("\tadmin")]
        [InlineData("admin\u007f")]
        [InlineData("admin\u0085")]
        [InlineData("admin\u2028")]
        public async Task UserWithAControlCharacter_IsNotPassedToTheAuthenticator(string user)
        {
            // an authenticator that accepts everybody: the name must not get that far
            var authenticator = new RecordingUserAuthenticator();
            ISessionContext? session = null;

            await using var server = Start(services => services.Add(authenticator), options => options.MaxAuthenticationAttempts(2));
            server.Server.SessionCreated += (_, args) => session = args.Context;

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            Assert.StartsWith("334 ", await client.CommandAsync("AUTH LOGIN"));
            Assert.StartsWith("334 ", await client.CommandAsync(Base64(user)));
            Assert.Equal("535 authentication failed, 1 attempt(s) remaining.", await client.CommandAsync(Base64("secret")));

            if (user.Contains('\0') == false)
            {
                // PLAIN separates its parts with NUL, a name cannot contain one
                Assert.Equal("535 authentication failed, 0 attempt(s) remaining.", await client.CommandAsync($"AUTH PLAIN {Base64($"\0{user}\0secret")}"));
                Assert.StartsWith("421 ", await client.ReadReplyAsync());
            }

            Assert.Empty(authenticator.Logins);
            Assert.False(session!.Authentication.IsAuthenticated);
        }

        [Fact]
        public async Task UserWithoutControlCharacters_IsPassedToTheAuthenticatorAsItIs()
        {
            var authenticator = new RecordingUserAuthenticator();

            await using var server = Start(services => services.Add(authenticator));
            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            Assert.StartsWith("235 ", await client.CommandAsync($"AUTH PLAIN {Base64("\0Jörg Müller <j.mueller@exämple.org>\0pass\tword")}"));

            // only the name is held to a rule, a password consists of whatever its owner chose
            Assert.Equal([("Jörg Müller <j.mueller@exämple.org>", "pass\tword")], authenticator.Logins);
        }

        [Theory]
        [InlineData("dXNlcg==", "user")]
        [InlineData(" dXNlcg== ", "user")]
        [InlineData("dXNlcg==\t", "user")]
        [InlineData("", "")]
        [InlineData("=", "")]
        [InlineData(" = ", "")]
        [InlineData("AA==", "\0")]
        public void Response_IsDecoded(string response, string expected)
        {
            Assert.True(AuthenticationExchange.TryDecodeBase64(response, out var value));
            Assert.Equal(expected, value);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("*")]
        [InlineData("==")]
        [InlineData("dXNlcg=")]
        [InlineData("dXNl cg==")]
        [InlineData("dXNl\tcg==")]
        [InlineData("dXNl\ncg==")]
        [InlineData("dXNl\r\ncg==")]
        [InlineData("dXNlcg==\n")]
        [InlineData("\ndXNlcg==")]
        [InlineData("dXNl\0cg==")]
        [InlineData("dXNl-cg==")]
        [InlineData("dXNlcg==dXNlcg==")]
        [InlineData("dXNlçg==")]
        public void WhatIsNotEncodedWithBase64_IsNotDecoded(string? response)
        {
            Assert.False(AuthenticationExchange.TryDecodeBase64(response, out var value));
            Assert.Null(value);
        }
    }
}
