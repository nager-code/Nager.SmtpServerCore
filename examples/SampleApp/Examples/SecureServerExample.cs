using Nager.SmtpServerCore.Storage;
using System;
using System.Threading;
using Nager.SmtpServerCore;
using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.Tracing;

namespace SampleApp.Examples
{
    public static class SecureServerExample
    {
        public static void Run()
        {
            var cancellationTokenSource = new CancellationTokenSource();

            var options = new SmtpServerOptionsBuilder()
                .ServerName("SmtpServer SampleApp")
                .Endpoint(builder =>
                    builder
                        .Port(9025, true)
                        .AllowUnsecureAuthentication(false)
                        .Certificate(SampleCertificate.Create()))
                .Build();

            var services = new SmtpServerServices
            {
                MessageStore = MessageStore.Null,
                UserAuthenticator = new SampleUserAuthenticator()
            };

            var server = new Nager.SmtpServerCore.SmtpServer(options, services);
            server.SessionCreated += OnSessionCreated;
            
            var serverTask = server.RunAsync(cancellationTokenSource.Token);

            SampleMailClient.Send(user: "user", password: "password", useSsl: true);

            cancellationTokenSource.Cancel();
            serverTask.WaitWithoutException();
        }

        static void OnSessionCreated(object sender, SessionEventArgs e)
        {
            Console.WriteLine("Session Created.");

            e.Context.CommandExecuting += OnCommandExecuting;
        }

        static void OnCommandExecuting(object sender, SmtpCommandEventArgs e)
        {
            Console.WriteLine("Command Executing.");

            new TracingSmtpCommandVisitor(Console.Out).Visit(e.Command);
        }
    }
}