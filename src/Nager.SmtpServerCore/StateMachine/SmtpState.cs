using System;
using System.Collections;
using System.Collections.Generic;

namespace Nager.SmtpServerCore.StateMachine
{
    internal sealed class SmtpState : IEnumerable
    {
        internal SmtpState(SmtpStateId stateId)
        {
            StateId = stateId;
        }

        internal void Add(string command)
        {
            Transitions.Add(command, new SmtpStateTransition(context => true, context => StateId));
        }

        internal void Add(string command, SmtpStateId state)
        {
            Transitions.Add(command, new SmtpStateTransition(context => true, context => state));
        }

        internal void Add(string command, Func<SmtpSessionContext, SmtpStateId> transitionDelegate)
        {
            Transitions.Add(command, new SmtpStateTransition(context => true, transitionDelegate));
        }

        internal void Add(string command, Func<SmtpSessionContext, bool> canAcceptDelegate)
        {
            Transitions.Add(command, new SmtpStateTransition(canAcceptDelegate, context => StateId));
        }

        internal void Add(string command, Func<SmtpSessionContext, bool> canAcceptDelegate, SmtpStateId state)
        {
            Transitions.Add(command, new SmtpStateTransition(canAcceptDelegate, context => state));
        }

        internal void Add(string command, Func<SmtpSessionContext, bool> canAcceptDelegate, Func<SmtpSessionContext, SmtpStateId> transitionDelegate)
        {
            Transitions.Add(command, new SmtpStateTransition(canAcceptDelegate, transitionDelegate));
        }

        /// <summary>
        /// Returns an enumerator that iterates through the transitions, the collection initializer syntax requires the state to be a collection.
        /// </summary>
        /// <returns>An enumerator for the transitions of the state.</returns>
        IEnumerator IEnumerable.GetEnumerator() => Transitions.GetEnumerator();

        internal SmtpStateId StateId { get; }

        internal IDictionary<string, SmtpStateTransition> Transitions { get; } = new Dictionary<string, SmtpStateTransition>(StringComparer.OrdinalIgnoreCase);
    }
}
