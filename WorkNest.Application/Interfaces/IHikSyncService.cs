using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using WorkNest.Application.DTOs.HikDevice;

namespace WorkNest.Application.Interfaces
{
    /// <summary>
    /// Hikvision machine ⇄ database sync (replaces the HIK_Access-Control Node scheduler, which can no longer
    /// reach SAC400). Each job reads the machines over ISAPI and writes the WN_HIK_* tables.
    /// </summary>
    public interface IHikSyncService
    {
        /// <summary>Job names accepted by <see cref="RunJobAsync"/>.</summary>
        IReadOnlyList<string> JobNames { get; }

        /// <summary>Runs one job now (skipped when that job is already running). Returns its status.</summary>
        Task<HikSyncJobStatus> RunJobAsync(string job);

        /// <summary>Last run of every job.</summary>
        IReadOnlyList<HikSyncJobStatus> GetStatus();

        /// <summary>"Test" button: connects to one machine now and saves online / offline. Null when the machine doesn't exist.</summary>
        Task<HikDeviceTestResult?> TestDeviceAsync(int deviceId);

        /// <summary>"Test all": tests every machine in parallel and saves online / offline.</summary>
        /// <summary><paramref name="onlyDeviceIds"/>: test only these machines (null = every machine).</summary>
        Task<List<HikDeviceTestResult>> TestAllDevicesAsync(IReadOnlyCollection<int>? onlyDeviceIds = null);

        /// <summary>First day the database keeps door events (older ones are deleted daily).</summary>
        DateTime EventsKeepFrom();

        /// <summary>"Load missing door events": reads [from, to] (days) from the machines in the background.</summary>
        Task<(HikEventBackfillStatus? Status, string? Error)> StartEventBackfillAsync(DateTime from, DateTime to, int? deviceId);

        /// <summary>The current / last backfill (null when none has run since the API started).</summary>
        HikEventBackfillStatus? GetEventBackfill();

        HikEventBackfillStatus? CancelEventBackfill();

        /// <summary>
        /// Copies ONE person's fingerprints, cards and face (the union over every reachable machine, plus the database vault) to the
        /// machines that lack them now — e.g. right after the person was given more machines. <paramref name="onlyDeviceIds"/>: write
        /// only to these machines (the union is still read from all). Offline machines are left to the periodic credential sync.
        /// </summary>
        Task<HikCredentialCopyResult> CopyPersonCredentialsAsync(string employeeNo, string name, IReadOnlyCollection<int>? onlyDeviceIds = null);

        /// <summary>
        /// A booking handed over to a new customer (BCC_01): the old booking's door-access people (WNB-{from}) move to the new
        /// booking (WNB-{to}) with its access end, as a renewal does. Returns how many people moved. Machines that cannot be
        /// reached are left to the pending-grant watcher.
        /// </summary>
        Task<int> MoveBookingAccessAsync(int fromBookingId, int toBookingId);
    }

    /// <summary>Result of <see cref="IHikSyncService.CopyPersonCredentialsAsync"/>.</summary>
    public sealed class HikCredentialCopyResult
    {
        /// <summary>Fingerprints / cards / faces written.</summary>
        public int Copied { get; set; }
        /// <summary>The person has a fingerprint on some machine, but no copy of it can be had (machines do not export it and the vault
        /// has none: it was registered directly on a machine) — one recapture through the system is needed.</summary>
        public bool FingerprintNeedsRecapture { get; set; }
        /// <summary>Machines that refused a fingerprint because it is already enrolled under another employee number (not counted as copied).</summary>
        public List<HikCredentialConflict> Conflicts { get; set; } = new();
    }

    /// <summary>A machine refused a fingerprint: the same finger is already registered under another employee number.</summary>
    public sealed class HikCredentialConflict
    {
        public int DeviceId { get; set; }
        public string DeviceName { get; set; } = string.Empty;
        public string DuplicateWith { get; set; } = string.Empty;
        public string? DuplicateName { get; set; }
    }
}
