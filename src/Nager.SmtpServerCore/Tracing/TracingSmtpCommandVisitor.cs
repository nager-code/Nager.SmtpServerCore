using Nager.SmtpServerCore.Mail;
using Nager.SmtpServerCore.Protocol;
using System;
using System.IO;
using System.Linq;

namespace Nager.SmtpServerCore.Tracing
{
    /// <summary>
    /// Tracing Smtp Command Visitor
    /// </summary>
    public sealed class TracingSmtpCommandVisitor : SmtpCommandVisitor
    {
        readonly TextWriter _output;

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="output">The output stream to write the command execution to.</param>
        public TracingSmtpCommandVisitor(TextWriter output)
        {
            ArgumentNullException.ThrowIfNull(output);

            _output = output;
        }

        /// <summary>
        /// Visit a command that the application has added.
        /// </summary>
        /// <param name="command">The command that is being visited.</param>
        protected override void VisitOther(SmtpCommand command)
        {
            ArgumentNullException.ThrowIfNull(command);

            // only the name, the parameters of a command that the library does not know could be confidential
            _output.WriteLine(command.Name);
        }

        /// <summary>
        /// Visit an AUTH command.
        /// </summary>
        /// <param name="command">The command that is being visited.</param>
        protected override void Visit(AuthCommand command)
        {
            // the parameter contains the credentials of the user, it must not end up in a log
            _output.WriteLine("AUTH: Mechanism={0}", command.Mechanism.Name);
        }

        /// <summary>
        /// Visit an DATA command.
        /// </summary>
        /// <param name="command">The command that is being visited.</param>
        protected override void Visit(DataCommand command)
        {
            _output.WriteLine("DATA");
        }

        /// <summary>
        /// Visit a HELO command.
        /// </summary>
        /// <param name="command">The command that is being visited.</param>
        protected override void Visit(HeloCommand command)
        {
            _output.WriteLine("HELO: DomainOrAddress={0}", command.DomainOrAddress);
        }

        /// <summary>
        /// Visit an EHLO command.
        /// </summary>
        /// <param name="command">The command that is being visited.</param>
        protected override void Visit(EhloCommand command)
        {
            _output.WriteLine("EHLO: DomainOrAddress={0}", command.DomainOrAddress);
        }

        /// <summary>
        /// Visit an MAIL command.
        /// </summary>
        /// <param name="command">The command that is being visited.</param>
        protected override void Visit(MailCommand command)
        {
            _output.WriteLine("MAIL: Address={0} Parameters={1}",
                command.Address.AsAddress(),
                string.Join(",", command.Parameters.Select(kvp => $"{kvp.Key}={kvp.Value}")));
        }

        /// <summary>
        /// Visit an NOOP command.
        /// </summary>
        /// <param name="command">The command that is being visited.</param>
        protected override void Visit(NoopCommand command)
        {
            _output.WriteLine("NOOP");
        }

        /// <summary>
        /// Visit an QUIT command.
        /// </summary>
        /// <param name="command">The command that is being visited.</param>
        protected override void Visit(QuitCommand command)
        {
            _output.WriteLine("QUIT");
        }

        /// <summary>
        /// Visit an RCPT command.
        /// </summary>
        /// <param name="command">The command that is being visited.</param>
        protected override void Visit(RcptCommand command)
        {
            _output.WriteLine("RCPT: Address={0}", command.Address.AsAddress());
        }

        /// <summary>
        /// Visit an RSET command.
        /// </summary>
        /// <param name="command">The command that is being visited.</param>
        protected override void Visit(RsetCommand command)
        {
            _output.WriteLine("RSET");
        }

        /// <summary>
        /// Visit an STARTTLS command.
        /// </summary>
        /// <param name="command">The command that is being visited.</param>
        protected override void Visit(StartTlsCommand command)
        {
            _output.WriteLine("STARTTLS");
        }
    }
}
