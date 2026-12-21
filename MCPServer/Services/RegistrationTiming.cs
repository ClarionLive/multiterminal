namespace MultiTerminal.MCPServer.Services
{
    /// <summary>
    /// Where one register_terminal call's time went (task cd0c3383). Filled by
    /// MessageBroker.DecideAndApplyRegistration and logged as one Info EXIT line; exposed to tests through
    /// MessageBroker.RegistrationTimingObserved, because the log line itself has no test seam.
    /// </summary>
    internal sealed class RegistrationTiming
    {
        public string Name { get; set; }

        public string Outcome { get; set; }

        public bool? Success { get; set; }

        public long TotalMs { get; set; }

        /// <summary>From the request first being seen (REST middleware) to the broker; null when unknown.</summary>
        public long? ReceivedToStartMs { get; set; }

        /// <summary>Waiting for the registration lock plus the decision under it; -1 if it never got there.</summary>
        public long LockMs { get; set; } = -1;

        /// <summary>TerminalRegistered subscribers, excluding the seed write.</summary>
        public long DispatchMs { get; set; }

        public long SeedMs { get; set; }

        /// <summary>True when the seed write was queued rather than run inline.</summary>
        public bool SeedQueued { get; set; }

        public string Seed { get; set; } = "none";

        public string Write { get; set; } = "none";

        public long PoolPendingWorkItems { get; set; }

        public int PoolThreadCount { get; set; }

        public string ToExitLine() =>
            $"RegisterTerminal EXIT: name='{Name}', outcome={Outcome}, success={Success}, totalMs={TotalMs}, " +
            $"receivedToStartMs={(ReceivedToStartMs.HasValue ? ReceivedToStartMs.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "n/a")}, " +
            $"lockMs={LockMs}, dispatchMs={DispatchMs}, seed={Seed} ({SeedMs}ms), write={Write}, " +
            $"pool.pending={PoolPendingWorkItems}, pool.threads={PoolThreadCount}";
    }
}
