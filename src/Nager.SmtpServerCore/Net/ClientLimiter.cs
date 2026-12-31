using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Nager.SmtpServerCore.Net
{
    /// <summary>
    /// Why a client is not served at the moment.
    /// </summary>
    internal enum ClientRefusal
    {
        /// <summary>
        /// The client is served.
        /// </summary>
        None,

        /// <summary>
        /// The address has as many sessions as one address may have at the same time.
        /// </summary>
        TooManySessions,

        /// <summary>
        /// The address has opened as many connections as one address may open in the period.
        /// </summary>
        TooManyConnections,

        /// <summary>
        /// The address is locked, too many logins from it have failed.
        /// </summary>
        Locked,
    }

    /// <summary>
    /// What the server tells one client from another by: the address with IPv4, the network with IPv6.
    /// </summary>
    /// <remarks>
    /// A host with IPv6 usually has a whole /64 network of addresses to choose from. Counted by address, every limit
    /// would be 2^64 times as high for it.
    /// </remarks>
    /// <param name="Bits">The address with IPv4, the first 64 bits of the address with IPv6.</param>
    /// <param name="IsIPv6">A value indicating whether the client uses IPv6.</param>
    internal readonly record struct ClientKey(ulong Bits, bool IsIPv6)
    {
        /// <summary>
        /// Returns the address as the server tells clients apart by it: an IPv4 address that is written as an IPv6 address is an IPv4 address.
        /// </summary>
        /// <remarks>
        /// An endpoint that listens on IPv4 and IPv6 reports its IPv4 clients as ::ffff:a.b.c.d. Those addresses share their first 64 bits,
        /// taken as IPv6 all clients with IPv4 would be one client.
        /// </remarks>
        /// <param name="address">The address of the client.</param>
        /// <returns>The address to tell the client by.</returns>
        internal static IPAddress Normalize(IPAddress address)
        {
            return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        }

        /// <summary>
        /// Returns the key of an address.
        /// </summary>
        /// <param name="address">The address of the client, as <see cref="Normalize"/> returns it.</param>
        /// <param name="key">The key of the client.</param>
        /// <returns>true if the address is an IPv4 or an IPv6 address.</returns>
        internal static bool TryCreate(IPAddress address, out ClientKey key)
        {
            Span<byte> bytes = stackalloc byte[16];

            if (address.TryWriteBytes(bytes, out var length))
            {
                if (address.AddressFamily == AddressFamily.InterNetwork && length == 4)
                {
                    key = new ClientKey(BinaryPrimitives.ReadUInt32BigEndian(bytes), false);
                    return true;
                }

                if (address.AddressFamily == AddressFamily.InterNetworkV6 && length == 16)
                {
                    key = new ClientKey(BinaryPrimitives.ReadUInt64BigEndian(bytes), true);
                    return true;
                }
            }

            key = default;
            return false;
        }

        /// <summary>
        /// Returns the address or the network of the client, e.g. for a log entry.
        /// </summary>
        /// <returns>The IPv4 address, or the IPv6 network in the form 2001:db8:1:2::/64.</returns>
        public override string ToString()
        {
            if (IsIPv6)
            {
                Span<byte> bytes = stackalloc byte[16];
                BinaryPrimitives.WriteUInt64BigEndian(bytes, Bits);

                return $"{new IPAddress(bytes)}/64";
            }

            Span<byte> address = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(address, (uint)Bits);

            return new IPAddress(address).ToString();
        }
    }

    /// <summary>
    /// What there is to report about a client that has been refused.
    /// </summary>
    /// <param name="Client">What the server tells the client by.</param>
    /// <param name="Report">true if the refusal is one that the log gets an entry for. Every refusal is counted, but somebody who
    /// floods the server must not fill its log as well: there is one entry for a client in <see cref="ClientLimiter.ReportInterval"/>.</param>
    /// <param name="Unreported">The number of refusals of the client that the log got no entry for since the last one.</param>
    internal readonly record struct RefusedClient(ClientKey Client, bool Report, int Unreported);

    /// <summary>
    /// A client that is served: the place that its session takes among the sessions of its address.
    /// </summary>
    internal sealed class ClientAdmission
    {
        readonly ClientLimiter _limiter;
        int _released;

        internal ClientAdmission(ClientLimiter limiter, ClientKey key)
        {
            _limiter = limiter;
            Key = key;
        }

        /// <summary>
        /// Gets what the server tells the client by.
        /// </summary>
        internal ClientKey Key { get; }

        /// <summary>
        /// Gets a value indicating whether the address is locked at the moment, no login from it is checked then.
        /// </summary>
        internal bool IsLocked => _limiter.IsLocked(Key);

        /// <summary>
        /// Counts a login that failed.
        /// </summary>
        /// <param name="lockedNow">true if this failure is the one that the address has been locked for.</param>
        /// <returns>true if the address is locked.</returns>
        internal bool AuthenticationFailed(out bool lockedNow) => _limiter.AuthenticationFailed(Key, out lockedNow);

        /// <summary>
        /// Decides whether the log gets an entry for a session of the client that is ended for its errors: one entry for a client in
        /// <see cref="ClientLimiter.ReportInterval"/>, as for its connections that are refused.
        /// </summary>
        /// <param name="unreported">The number of such sessions of the client that the log got no entry for since the last one.</param>
        /// <returns>true if the log gets an entry.</returns>
        internal bool ReportTooManyErrors(out int unreported) => _limiter.ReportTooManyErrors(Key, out unreported);

        /// <summary>
        /// Gives the place back when the session has ended, only the first call does.
        /// </summary>
        internal void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _limiter.Release(Key);
            }
        }
    }

    /// <summary>
    /// Remembers the clients beyond their sessions, so that one address cannot take all session slots of the server
    /// or guess passwords by connecting again and again.
    /// </summary>
    /// <remarks>
    /// The limits of a session end with the session, a client that connects again starts from zero. What is counted here is counted
    /// by address: the sessions that an address has at the moment, the connections that it opened in a period and the logins from it
    /// that failed in a period. A period starts with the first connection or failure that is counted and is not moved by the next ones.
    /// </remarks>
    internal sealed class ClientLimiter
    {
        /// <summary>
        /// The number of addresses that are remembered at most. An address is forgotten when it has no session and its periods are over.
        /// </summary>
        internal const int DefaultMaxTrackedClients = 100_000;

        /// <summary>
        /// The time in which the log gets one entry for the refusals of a client.
        /// </summary>
        internal static readonly TimeSpan ReportInterval = TimeSpan.FromMinutes(1);

        const int FirstCleanup = 1024;
        static readonly TimeSpan MinCleanupInterval = TimeSpan.FromSeconds(1);

        readonly Lock _gate = new Lock();
        readonly Dictionary<ClientKey, Client> _clients = new Dictionary<ClientKey, Client>();
        readonly TimeProvider _timeProvider;
        readonly IReadOnlyList<IPNetwork> _trustedNetworks;
        readonly int _maxSessions;
        readonly int _maxConnections;
        readonly TimeSpan _connectionPeriod;
        readonly int _maxFailures;
        readonly TimeSpan _failurePeriod;
        readonly int _maxTrackedClients;
        int _cleanupAt = FirstCleanup;
        long _lastCleanup;

        /// <summary>
        /// Creates the limiter of a server.
        /// </summary>
        /// <param name="options">The options of the server with the limits, a limit of zero is not applied.</param>
        /// <param name="timeProvider">The clock that the periods are measured with.</param>
        /// <param name="maxTrackedClients">The number of addresses that are remembered at most.</param>
        internal ClientLimiter(SmtpServerOptions options, TimeProvider timeProvider, int maxTrackedClients = DefaultMaxTrackedClients)
        {
            _timeProvider = timeProvider;
            _trustedNetworks = options.TrustedNetworks;
            _maxSessions = options.MaxConcurrentSessionsPerClient;
            _maxConnections = options.MaxConnectionsPerClient;
            _connectionPeriod = options.ConnectionsPerClientPeriod;
            _maxFailures = options.MaxAuthenticationFailuresPerClient;
            _failurePeriod = options.AuthenticationFailuresPerClientPeriod;
            _maxTrackedClients = maxTrackedClients;
            _lastCleanup = timeProvider.GetTimestamp();
        }

        /// <summary>
        /// Gets the number of addresses that are remembered at the moment.
        /// </summary>
        internal int TrackedClients
        {
            get
            {
                lock (_gate)
                {
                    return _clients.Count;
                }
            }
        }

        /// <summary>
        /// Decides whether a client that has connected is served, and counts its session and its connection if it is.
        /// </summary>
        /// <param name="address">The address of the client, null if the listener of the endpoint did not report one.</param>
        /// <param name="admission">The place of the session among the sessions of its address, it has to be released when the session has
        /// ended. null for a client that is refused and for a client that no limit applies to.</param>
        /// <param name="refused">What there is to report about a client that is refused.</param>
        /// <returns>The reason why the client is refused, <see cref="ClientRefusal.None"/> if it is served.</returns>
        internal ClientRefusal TryAdmit(IPAddress? address, out ClientAdmission? admission, out RefusedClient refused)
        {
            admission = null;
            refused = default;

            if (address == null || (_maxSessions <= 0 && _maxConnections <= 0 && _maxFailures <= 0))
            {
                return ClientRefusal.None;
            }

            address = ClientKey.Normalize(address);

            if (IsTrusted(address) || ClientKey.TryCreate(address, out var key) == false)
            {
                return ClientRefusal.None;
            }

            lock (_gate)
            {
                if (_clients.TryGetValue(key, out var client) == false)
                {
                    if (HasRoom() == false)
                    {
                        // More addresses than can be remembered: the client is served without being counted. Refusing it would let
                        // somebody with that many addresses lock everybody else out, and the session slots still limit what is used.
                        return ClientRefusal.None;
                    }

                    client = new Client();
                    _clients.Add(key, client);
                }

                if (IsLocked(client))
                {
                    refused = Refused(key, client);

                    return ClientRefusal.Locked;
                }

                if (_maxSessions > 0 && client.Sessions >= _maxSessions)
                {
                    refused = Refused(key, client);

                    return ClientRefusal.TooManySessions;
                }

                if (_maxConnections > 0)
                {
                    if (client.Connections > 0 && HasPassed(client.ConnectionsSince, _connectionPeriod))
                    {
                        client.Connections = 0;
                    }

                    if (client.Connections >= _maxConnections)
                    {
                        refused = Refused(key, client);

                        return ClientRefusal.TooManyConnections;
                    }

                    if (client.Connections++ == 0)
                    {
                        client.ConnectionsSince = _timeProvider.GetTimestamp();
                    }
                }

                client.Sessions++;
            }

            admission = new ClientAdmission(this, key);

            return ClientRefusal.None;
        }

        /// <summary>
        /// Gives the place of a session back.
        /// </summary>
        /// <param name="key">The key of the client whose session has ended.</param>
        internal void Release(ClientKey key)
        {
            lock (_gate)
            {
                if (_clients.TryGetValue(key, out var client) == false)
                {
                    return;
                }

                client.Sessions--;

                if (IsForgettable(client))
                {
                    _clients.Remove(key);
                }
            }
        }

        /// <summary>
        /// Counts a login that failed.
        /// </summary>
        /// <param name="key">The key of the client.</param>
        /// <param name="lockedNow">true if this failure is the one that the address has been locked for.</param>
        /// <returns>true if the address is locked.</returns>
        internal bool AuthenticationFailed(ClientKey key, out bool lockedNow)
        {
            lockedNow = false;

            if (_maxFailures <= 0)
            {
                return false;
            }

            lock (_gate)
            {
                // an address with a session is not forgotten
                if (_clients.TryGetValue(key, out var client) == false)
                {
                    return false;
                }

                if (IsLocked(client))
                {
                    return true;
                }

                if (client.Failures > 0 && HasPassed(client.FailuresSince, _failurePeriod))
                {
                    client.Failures = 0;
                }

                var now = _timeProvider.GetTimestamp();

                if (client.Failures++ == 0)
                {
                    client.FailuresSince = now;
                }

                if (client.Failures < _maxFailures)
                {
                    return false;
                }

                // The lock lasts a whole period from the failure that caused it. Otherwise a client whose last guess comes at the end
                // of the period would be free to go on a moment later.
                client.Failures = 0;
                client.IsLocked = true;
                client.LockedSince = now;
                lockedNow = true;

                return true;
            }
        }

        /// <summary>
        /// Returns a value indicating whether an address is locked at the moment.
        /// </summary>
        /// <param name="key">The key of the client.</param>
        /// <returns>true if too many logins from the address have failed and the period of the lock is not over.</returns>
        internal bool IsLocked(ClientKey key)
        {
            lock (_gate)
            {
                return _clients.TryGetValue(key, out var client) && IsLocked(client);
            }
        }

        /// <summary>
        /// Decides whether the log gets an entry for a session that is ended for its errors.
        /// </summary>
        /// <param name="key">The key of the client.</param>
        /// <param name="unreported">The number of such sessions of the client that the log got no entry for since the last one.</param>
        /// <returns>true if the log gets an entry.</returns>
        internal bool ReportTooManyErrors(ClientKey key, out int unreported)
        {
            lock (_gate)
            {
                // an address with a session is not forgotten
                if (_clients.TryGetValue(key, out var client) == false)
                {
                    unreported = 0;

                    return true;
                }

                return Report(ref client.EndedSessions, out unreported);
            }
        }

        /// <summary>
        /// Decides whether the log gets an entry for a refusal.
        /// </summary>
        RefusedClient Refused(ClientKey key, Client client)
        {
            return new RefusedClient(key, Report(ref client.Refusals, out var unreported), unreported);
        }

        /// <summary>
        /// Decides whether the log gets an entry for something that a client can do as often as it likes.
        /// </summary>
        /// <param name="reports">What has been reported about the client.</param>
        /// <param name="unreported">The number of times that the log got no entry since the last one.</param>
        /// <returns>true if the log gets an entry.</returns>
        bool Report(ref Reports reports, out int unreported)
        {
            if (IsQuiet(reports))
            {
                reports.Unreported++;
                unreported = 0;

                return false;
            }

            unreported = reports.Unreported;

            reports.Reported = true;
            reports.ReportedAt = _timeProvider.GetTimestamp();
            reports.Unreported = 0;

            return true;
        }

        /// <summary>
        /// Returns a value indicating whether the log has got an entry about a client so recently that it does not get another one.
        /// </summary>
        bool IsQuiet(Reports reports) => reports.Reported && HasPassed(reports.ReportedAt, ReportInterval) == false;

        bool IsTrusted(IPAddress address)
        {
            foreach (var network in _trustedNetworks)
            {
                if (network.Contains(address))
                {
                    return true;
                }
            }

            return false;
        }

        bool HasPassed(long since, TimeSpan period) => _timeProvider.GetElapsedTime(since) >= period;

        bool IsLocked(Client client)
        {
            if (client.IsLocked && HasPassed(client.LockedSince, _failurePeriod))
            {
                client.IsLocked = false;
            }

            return client.IsLocked;
        }

        /// <summary>
        /// Returns a value indicating whether nothing has to be remembered about a client any more.
        /// </summary>
        bool IsForgettable(Client client)
        {
            return client.Sessions <= 0
                && (client.Connections == 0 || HasPassed(client.ConnectionsSince, _connectionPeriod))
                && (client.Failures == 0 || HasPassed(client.FailuresSince, _failurePeriod))
                && IsLocked(client) == false
                && IsQuiet(client.Refusals) == false
                && IsQuiet(client.EndedSessions) == false;
        }

        /// <summary>
        /// Returns a value indicating whether another address can be remembered, and forgets the addresses that nothing is known about any more.
        /// </summary>
        bool HasRoom()
        {
            if (_clients.Count < _cleanupAt && _clients.Count < _maxTrackedClients)
            {
                return true;
            }

            // When the table is full of addresses that cannot be forgotten yet, looking at all of them for every connection would
            // cost more than the connection itself.
            if (_clients.Count < _maxTrackedClients || _timeProvider.GetElapsedTime(_lastCleanup) >= MinCleanupInterval)
            {
                foreach (var (key, client) in _clients)
                {
                    if (IsForgettable(client))
                    {
                        // an entry of a dictionary can be removed while its entries are enumerated
                        _clients.Remove(key);
                    }
                }

                _lastCleanup = _timeProvider.GetTimestamp();
                _cleanupAt = Math.Max(FirstCleanup, _clients.Count * 2);
            }

            return _clients.Count < _maxTrackedClients;
        }

        sealed class Client
        {
            internal int Sessions;

            internal int Connections;
            internal long ConnectionsSince;

            internal int Failures;
            internal long FailuresSince;

            internal bool IsLocked;
            internal long LockedSince;

            internal Reports Refusals;
            internal Reports EndedSessions;
        }

        /// <summary>
        /// What the log has been told about something that a client can do as often as it likes.
        /// </summary>
        struct Reports
        {
            internal bool Reported;
            internal long ReportedAt;
            internal int Unreported;
        }
    }
}
