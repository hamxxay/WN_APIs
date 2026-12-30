using System.Text.Json.Serialization;

namespace WorkNest.Application.DTOs.HikDevice
{
    /// <summary>
    /// Connection details for one Hikvision terminal (internal only — never returned to clients).
    /// </summary>
    public class HikDeviceConnection
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Host { get; set; } = string.Empty;
        public string? Host2 { get; set; }
        public int Port { get; set; } = 80;
        public bool UseHttps { get; set; }
        public string Username { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public bool Online { get; set; }
        public string? Code { get; set; }
    }

    /// <summary>
    /// Result of a single ISAPI call against a terminal.
    /// </summary>
    public class HikIsapiResult
    {
        public bool Ok { get; set; }
        public string? Error { get; set; }
        public string? SubStatusCode { get; set; }
        /// <summary>The machine could not be reached (offline / network) — the operation can be queued.</summary>
        public bool Unreachable { get; set; }
        /// <summary>addFingerprint: the machine already has this print under another employee # (cardReaderRecvStatus 5).</summary>
        public string? DuplicateWith { get; set; }

        public static HikIsapiResult Success() => new() { Ok = true };
        public static HikIsapiResult Fail(string error, string? subStatusCode = null) => new() { Ok = false, Error = error, SubStatusCode = subStatusCode };
    }

    public class HikCardCaptureResult : HikIsapiResult
    {
        public string? CardNo { get; set; }
    }

    public class HikFingerprintCaptureResult : HikIsapiResult
    {
        public string? FingerData { get; set; }
        public string? Quality { get; set; }
    }

    public class HikFaceCaptureResult : HikIsapiResult
    {
        public byte[]? Jpeg { get; set; }
    }

    /// <summary>
    /// Request body for enrolling a fingerprint / card / face for a booking attendant.
    /// The person is created on the booked room's machine + every Entrance machine, the credential
    /// is captured on the room's machine and then copied to the Entrance machines.
    /// </summary>
    public class HikEnrollRequest
    {
        /// <summary>Fingerprint slot 1–10 (fingerprint only). Machines are chosen by the server:
        /// the booked room's machine (capture) + every Entrance machine.</summary>
        public int FingerNo { get; set; } = 1;

        /// <summary>Card only: a typed card number. When set, the card is attached directly instead of
        /// waiting for a tap on the room machine's reader.</summary>
        public string? CardNo { get; set; }

        /// <summary>
        /// Machine to capture on. Staff: one of the staff member's online machines (required). Attendants of a shared space
        /// with no room machine: one of the booking's online entrance machines (optional; default = the first online one by
        /// name). Ignored for a room that has its own machine (capture is always on the room machine).
        /// </summary>
        public int? CaptureDeviceId { get; set; }
    }

    public class HikEnrollDeviceResultDto
    {
        public int DeviceId { get; set; }
        public string Device { get; set; } = string.Empty;
        public bool Ok { get; set; }
        /// <summary>Machine was offline: the change is in WN_HIK_PendingOps and applies when it reconnects.</summary>
        public bool Queued { get; set; }
        public string? Error { get; set; }
        /// <summary>Read back from the machine after saving: true = found there, false = missing, null = could not check.</summary>
        public bool? Verified { get; set; }
    }

    public class HikEnrollResultDto
    {
        public bool Ok { get; set; }
        public string Type { get; set; } = string.Empty;
        /// <summary>Machine ID (WN_HIK_PersonMap.MachineID) — the person's number on the machines.</summary>
        public string? MachineId { get; set; }
        public string? Error { get; set; }
        public string? CardNo { get; set; }
        public string? Quality { get; set; }
        public List<HikEnrollDeviceResultDto> Devices { get; set; } = new();
        /// <summary>Machines the credential was confirmed on by reading it back.</summary>
        public int VerifiedCount { get; set; }
        /// <summary>Machines that should have it now (online; queued machines are counted separately).</summary>
        public int TargetCount { get; set; }
        public int QueuedCount { get; set; }
        /// <summary>E.g. "Saved on 3 of 3 machines · 1 machine offline (queued)".</summary>
        public string? Summary { get; set; }
    }

    /// <summary>
    /// Person + booking context used to register an attendant on the terminals.
    /// </summary>
    public class HikAttendantContext
    {
        public int PersonId { get; set; }
        public int BookingDetailId { get; set; }
        public string Name { get; set; } = string.Empty;
        /// <summary>WN_Persons.Email — the only account that may unlock this person's door from the app.</summary>
        public string? Email { get; set; }
        public string IdType { get; set; } = string.Empty;
        public string IdNumber { get; set; } = string.Empty;
        public DateTime? StartDateTime { get; set; }
        public DateTime? EndDateTime { get; set; }
        /// <summary>Booked space code — matched against WN_HIK_Devices.Code to find the room's machine.</summary>
        public string? SpaceCode { get; set; }
        public string? SpaceName { get; set; }
        /// <summary>WN_BookingDetails.SpaceCategory as shown in the CMS (e.g. "Shared Space", "SharedSpace", "Private Office").</summary>
        public string? SpaceCategory { get; set; }
        /// <summary>WN_SpaceTypes.Name of the booked space (e.g. "Shared Space", "Co-Working Space").</summary>
        public string? SpaceTypeName { get; set; }
        /// <summary>WN_SpaceCategories.Label of the space type's category (e.g. "Shared Space").</summary>
        public string? SpaceTypeCategory { get; set; }
        /// <summary>A shared space (category or space type naming "Shared"): it has no room machine of its own, so its people
        /// are enrolled on the location's entrance machines only.</summary>
        public bool IsSharedSpace =>
            new[] { SpaceCategory, SpaceTypeName, SpaceTypeCategory }.Any(v => v != null && v.Contains("Shared", StringComparison.OrdinalIgnoreCase));
        /// <summary>The booking's IdGUID: details sharing it are rooms of one booking.</summary>
        public Guid? BookingGuid { get; set; }
        /// <summary>WN_AccessStatus.IsEnabled — the Access Status tick in Step 3.</summary>
        public bool IsEnabled { get; set; } = true;
        /// <summary>Machine employee # from WN_HIK_PersonMap (null until first enrollment).</summary>
        public string? EmployeeNo { get; set; }
        /// <summary>Booking access suspended for an overdue challan (no active manual extension).</summary>
        public bool IsSuspended { get; set; }
        /// <summary>What the machines should do for this person: Access Status tick AND not suspended.</summary>
        public bool AllowedOnMachines => IsEnabled && !IsSuspended;
    }

    /// <summary>Result of giving an enrolled person the door machines of one more room of the same booking.</summary>
    public sealed class HikRoomAccessResultDto
    {
        public bool Ok { get; set; }
        public string? MachineId { get; set; }
        public List<HikEnrollDeviceResultDto> Devices { get; set; } = new();
        public int CredentialsCopied { get; set; }
        public string? Warning { get; set; }
        /// <summary>The person is not enrolled on any machine yet: nothing to do.</summary>
        public bool Skipped { get; set; }
    }

    /// <summary>
    /// GET api/bookings/{bookingDetailId}/room-machine: the machine a fingerprint / face / card of this booked room is
    /// captured on (same choice as the enrolment itself), so the staff app can disable enrolment with the reason.
    /// </summary>
    public class HikRoomMachineStatusDto
    {
        /// <summary>False when it could not be worked out (nobody is assigned to the room yet): enrolment then reports it.</summary>
        public bool Checked { get; set; }
        /// <summary>The capture machine's name (null: no machine is linked to the room).</summary>
        public string? Name { get; set; }
        public bool Online { get; set; }
        /// <summary>Enrolment can start now (a room machine exists and is online).</summary>
        public bool CanEnrol { get; set; }
        /// <summary>Why enrolment can't start (null when it can, or when not checked).</summary>
        public string? Reason { get; set; }
        /// <summary>The capture machine's id (null: no machine).</summary>
        public int? DeviceId { get; set; }
        /// <summary>Shared space without a room machine: people are enrolled on the location's entrance machines only, and
        /// the capture machine may be chosen among <see cref="EntranceMachines"/> (request CaptureDeviceId).</summary>
        public bool EntranceOnly { get; set; }
        /// <summary>EntranceOnly: the online entrance machines to capture on, by name (empty otherwise).</summary>
        public List<HikMachineOptionDto> EntranceMachines { get; set; } = new();
    }

    /// <summary>A machine to pick (id + name).</summary>
    public class HikMachineOptionDto
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    /// <summary>
    /// Result of pushing an Access Status tick/untick to the machines (block / unblock).
    /// </summary>
    public class HikAccessSyncResultDto
    {
        public bool Enabled { get; set; }
        /// <summary>People that exist on the machines (enrolled at least once).</summary>
        public int People { get; set; }
        /// <summary>People skipped because they were never enrolled on a machine.</summary>
        public int NotEnrolled { get; set; }
        /// <summary>The booking is suspended for an overdue challan, so the machines keep the person blocked.</summary>
        public bool Suspended { get; set; }
        public string? Error { get; set; }
        public List<HikEnrollDeviceResultDto> Devices { get; set; } = new();
    }

    /// <summary>
    /// Challan-based access suspension for the booking behind a booked space (WN_HIK_BookingAccessSuspensions).
    /// </summary>
    public class HikAccessSuspensionDto
    {
        /// <summary>An open suspension exists (an overdue challan is unpaid).</summary>
        public bool Open { get; set; }
        /// <summary>Access is blocked right now (open and no active manual extension).</summary>
        public bool Suspended { get; set; }
        /// <summary>A manual extension is active (access allowed through OverrideUntil).</summary>
        public bool Extended { get; set; }
        public int? SuspensionId { get; set; }
        public int? BookingId { get; set; }
        public string? Reason { get; set; }
        public string? SuspendedAt { get; set; }
        public string? InvoiceNumber { get; set; }
        public string? DueOn { get; set; }
        public decimal? GrandTotal { get; set; }
        public decimal? BalanceDue { get; set; }
        public string? OverrideUntil { get; set; }
        public string? OverrideByEmail { get; set; }
        public string? OverrideReason { get; set; }
    }

    public class HikAccessExtendRequest
    {
        /// <summary>Last day access is allowed (yyyy-MM-dd).</summary>
        public string OverrideUntil { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
    }

    /// <summary>Admin dashboard "Door access" card: machines, queued machine operations and suspended bookings.</summary>
    public class HikAccessOverviewDto
    {
        public int Devices { get; set; }
        public int DevicesOnline { get; set; }
        public int DevicesOffline { get; set; }
        /// <summary>Operations waiting in WN_HIK_PendingOps for offline machines.</summary>
        public int PendingOps { get; set; }
        public int PendingOpsDevices { get; set; }
        /// <summary>Running bookings blocked right now (open suspension, no active temporary access).</summary>
        public int Suspended { get; set; }
        /// <summary>Running bookings on temporary access (open suspension, OverrideUntil today or later).</summary>
        public int Extended { get; set; }
        /// <summary>Temporary access that ends within EndingSoonDays.</summary>
        public int EndingSoon { get; set; }
        public int EndingSoonDays { get; set; }
        public List<HikSuspendedBookingDto> Items { get; set; } = new();
    }

    public class HikSuspendedBookingDto
    {
        public int SuspensionId { get; set; }
        public int BookingId { get; set; }
        /// <summary>A booked space of the booking — used for the temporary access call.</summary>
        public int BookingDetailId { get; set; }
        public string? Customer { get; set; }
        public string? Space { get; set; }
        public int SpaceCount { get; set; }
        public string? BookingEnd { get; set; }
        public int EnrolledPeople { get; set; }
        public string? Reason { get; set; }
        public string? SuspendedAt { get; set; }
        public bool Extended { get; set; }
        public bool EndingSoon { get; set; }
        public string? OverrideUntil { get; set; }
        public string? OverrideByEmail { get; set; }
        public string? OverrideReason { get; set; }
    }

    /// <summary>One booking whose machine state must change, from WN_HIK_AccessSuspension_Run.</summary>
    public class HikAccessSuspensionChange
    {
        public int SuspensionId { get; set; }
        public int BookingId { get; set; }
        public bool ShouldBlock { get; set; }
    }

    /// <summary>Challans (invoices) of the booking behind a booked space — shown in Step 3.</summary>
    public class HikBookingChallansDto
    {
        public int? BookingId { get; set; }
        public string? ChallanNumber { get; set; }
        public string? ChallanValidUntil { get; set; }
        public decimal TotalBalanceDue { get; set; }
        public int OverdueCount { get; set; }
        public List<HikChallanDto> Challans { get; set; } = new();
    }

    public class HikChallanDto
    {
        public int Id { get; set; }
        public string? InvoiceNumber { get; set; }
        public string Type { get; set; } = string.Empty;
        public string? IssuedOn { get; set; }
        public string? DueOn { get; set; }
        public string? PeriodStart { get; set; }
        public string? PeriodEnd { get; set; }
        public decimal GrandTotal { get; set; }
        public decimal PaidTotal { get; set; }
        public decimal BalanceDue { get; set; }
        /// <summary>Unpaid | Paid | Partial | Overdue</summary>
        public string Status { get; set; } = string.Empty;
        /// <summary>Unpaid / Overdue with the due date passed — this is what suspends access.</summary>
        public bool IsOverdue { get; set; }
    }

    /// <summary>CMS page Unpaid Bill Blocks: GET api/access-suspensions/blocked-people.</summary>
    public class UnpaidBlocksPeopleDto
    {
        /// <summary>The block switch is on (and not off in server settings).</summary>
        public bool SwitchOn { get; set; }
        /// <summary>Days after the due date before blocking (the switch's setting); null = not set.</summary>
        public int? GraceDays { get; set; }
        public List<BlockedPersonDto> Items { get; set; } = new();
    }

    public class BlockedPersonDto
    {
        public int SuspensionId { get; set; }
        public int BookingId { get; set; }
        public int BookingDetailId { get; set; }
        public int PersonId { get; set; }
        public string? Name { get; set; }
        /// <summary>Machine ID; null = not enrolled on the machines (nothing to block).</summary>
        public string? EmployeeNo { get; set; }
        /// <summary>The customer themselves (their e-mail is the customer's); the others are employees.</summary>
        public bool IsCustomer { get; set; }
        public string? Customer { get; set; }
        public string? Space { get; set; }
        public string? Location { get; set; }
        public string? Reason { get; set; }
        public string? InvoiceNumber { get; set; }
        public string? BlockedSince { get; set; }
        /// <summary>The block has been sent to the machines (or queued for an offline one).</summary>
        public bool MachinesBlocked { get; set; }
        /// <summary>Temporary access (manual extension) until this date; null = none.</summary>
        public string? TemporaryAccessUntil { get; set; }
    }

    /// <summary>CMS page Unpaid Bill Blocks: GET api/access-suspensions/overdue-invoices.</summary>
    public class UnpaidBlocksInvoicesDto
    {
        public bool SwitchOn { get; set; }
        public int? GraceDays { get; set; }
        public List<OverdueInvoiceDto> Items { get; set; } = new();
    }

    public class OverdueInvoiceDto
    {
        public int InvoiceId { get; set; }
        public string? InvoiceNumber { get; set; }
        public int BookingId { get; set; }
        public string? Customer { get; set; }
        public string? Space { get; set; }
        public string? Location { get; set; }
        public string? DueOn { get; set; }
        public int DaysOverdue { get; set; }
        public decimal GrandTotal { get; set; }
        public decimal PaidTotal { get; set; }
        public decimal BalanceDue { get; set; }
        /// <summary>blocked | blocks-on | next-check | partly-paid | awaiting-approval | switch-off | days-not-set</summary>
        public string BlockState { get; set; } = "";
        /// <summary>Plain words for <see cref="BlockState"/>, e.g. "Blocked since 12 Oct 2026" or "Blocks on 5 Jan 2027".</summary>
        public string BlockLabel { get; set; } = "";
        public string? BlockedSince { get; set; }
        public string? BlocksOn { get; set; }
    }
}
