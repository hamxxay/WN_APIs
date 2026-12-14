using System.Collections.Generic;

namespace WorkNest.Application.DTOs.HikDevice
{
    /// <summary>Result of moving a transferred room's people from the old room's machines to the new room's machines.</summary>
    public sealed class RoomDoorMoveResult
    {
        /// <summary>Enrolled people handled.</summary>
        public int People { get; set; }
        /// <summary>Machines where a change was queued (offline or behind earlier pending changes).</summary>
        public List<string> Queued { get; set; } = new();
        public List<string> Errors { get; set; } = new();
        /// <summary>Credential copy note (duplicate fingerprint, recapture needed, copy delayed).</summary>
        public string? Warning { get; set; }
    }
}
