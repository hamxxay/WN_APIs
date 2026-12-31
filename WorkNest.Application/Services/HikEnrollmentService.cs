using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using WorkNest.Application.DTOs.HikDevice;
using WorkNest.Application.Interfaces;

namespace WorkNest.Application.Services
{
    /// <summary>
    /// Enrolls booking attendants on Hikvision terminals: registers the person (with the booking's
    /// validity window) on every selected machine, captures the credential on one machine, then
    /// copies it to the rest — the same flow as the HIK_Access-Control Users page.
    /// </summary>
    public partial class HikEnrollmentService : IHikEnrollmentService
    {
        private readonly IDbRepository _db;
        private readonly IHikIsapiClient _isapi;
        private readonly ILogger<HikEnrollmentService> _logger;
        private readonly IOrderStatusService _orderStatus;
        private readonly IBusinessClock _clock;
        private readonly IRecordScopeRepository _scope;

        /// <summary>Copies a person's fingerprints / cards / face to newly given machines (null in tests).</summary>
        private readonly IHikSyncService? _sync;

        /// <summary>Rooms of a multi-room booking (null in tests that never use one): a person on two rooms is put on both rooms' machines.</summary>
        private readonly IBookingRoomsRepository? _rooms;

        public HikEnrollmentService(IDbRepository db, IHikIsapiClient isapi, ILogger<HikEnrollmentService> logger, IOrderStatusService orderStatus, IBusinessClock clock, IRecordScopeRepository scope, IHikSyncService? sync = null,
            IBookingRoomsRepository? rooms = null)
        {
            _rooms = rooms;
            _sync = sync;
            _clock = clock;
            _scope = scope;
            _db = db;
            _isapi = isapi;
            _logger = logger;
            _orderStatus = orderStatus;
        }

        public async Task<HikEnrollResultDto> EnrollFingerprintAsync(int bookingDetailId, int personId, HikEnrollRequest request)
        {
            var prep = await PrepareAsync("fingerprint", bookingDetailId, personId, request);
            return prep.Failed ?? await RunFingerprintAsync(prep, request);
        }

        public async Task<HikEnrollResultDto> EnrollCardAsync(int bookingDetailId, int personId, HikEnrollRequest request)
        {
            var invalid = ValidateCardNo("card", request);
            if (invalid != null) return invalid;
            var prep = await PrepareAsync("card", bookingDetailId, personId, request);
            return prep.Failed ?? await RunCardAsync(prep, request);
        }

        public async Task<HikEnrollResultDto> EnrollFaceAsync(int bookingDetailId, int personId, HikEnrollRequest request)
        {
            var prep = await PrepareAsync("face", bookingDetailId, personId, request);
            return prep.Failed ?? await RunFaceAsync(prep);
        }

        // ---- Capture on prep.Capture → copy to prep.Others → queue for prep.Offline ------
        // Shared by booking attendants and staff (HikEnrollmentService.Staff.cs).

        private async Task<HikEnrollResultDto> RunFingerprintAsync(Prepared prep, HikEnrollRequest? request)
        {
            var fingerNo = request?.FingerNo is >= 1 and <= 10 ? request.FingerNo : 1;

            var capture = await _isapi.CaptureFingerprintAsync(prep.Capture!, fingerNo);
            if (!capture.Ok) return Fail(prep, capture.Error);
            if (prep.RegisterAfterCapture != null && await prep.RegisterAfterCapture() is { } notRegistered) return notRegistered;

            var added = await _isapi.AddFingerprintAsync(prep.Capture!, prep.EmployeeNo, capture.FingerData!, fingerNo);
            if (!added.Ok) return Fail(prep, added.DuplicateWith != null ? await DuplicateMessageAsync("fingerprint", prep.Capture!, added.DuplicateWith) : added.Error);

            try { await _db.SaveHikFingerprintTemplateDbAsync(prep.EmployeeNo, prep.Context!.Name, fingerNo, capture.FingerData!); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to vault fingerprint for employee #{Emp}", prep.EmployeeNo); }

            await ReplicateAsync(prep,
                d => _isapi.AddFingerprintAsync(d, prep.EmployeeNo, capture.FingerData!, fingerNo),
                grant => AddPrint(grant, capture.FingerData!, fingerNo), duplicateKind: "fingerprint");
            await VerifyAsync(prep, "fingerprint", async d =>
                await _isapi.ReadFingerprintsAsync(d, prep.EmployeeNo) is { } prints ? prints.Any(p => p.FingerPrintId == fingerNo) : null);
            prep.Result.Ok = true;
            prep.Result.Quality = capture.Quality;
            return prep.Result;
        }

        /// <summary>"This fingerprint is already registered under ID #1054 (Ali Khan)." — the name is read from the refusing machine.</summary>
        private async Task<string> DuplicateMessageAsync(string kind, HikDeviceConnection device, string duplicateWith)
        {
            string? name = null;
            if (duplicateWith != "?")
            {
                try { name = (await _isapi.GetPersonRecordAsync(device, duplicateWith)).Person?["name"]?.ToString(); }
                catch (Exception ex) { _logger.LogDebug(ex, "Could not look up the name of #{Emp} on {Device}", duplicateWith, device.Id); }
            }
            return DuplicateMessage(kind, duplicateWith, name);
        }

        public static string DuplicateMessage(string kind, string duplicateWith, string? name) =>
            $"This {kind} is already registered under ID {(duplicateWith == "?" ? "of another person" : "#" + duplicateWith)}" +
            (string.IsNullOrWhiteSpace(name) ? "" : $" ({name.Trim()})") + ".";

        private async Task<HikEnrollResultDto> RunCardAsync(Prepared prep, HikEnrollRequest? request)
        {
            var cardNo = request?.CardNo?.Trim();
            if (string.IsNullOrEmpty(cardNo))
            {
                var capture = await _isapi.CaptureCardAsync(prep.Capture!);
                if (!capture.Ok) return Fail(prep, capture.Error);
                cardNo = capture.CardNo!;
            }
            if (prep.RegisterAfterCapture != null && await prep.RegisterAfterCapture() is { } notRegistered) return notRegistered;

            var added = await _isapi.AddCardAsync(prep.Capture!, prep.EmployeeNo, cardNo);
            if (!added.Ok) return Fail(prep, added.Error);

            await ReplicateAsync(prep,
                d => _isapi.AddCardAsync(d, prep.EmployeeNo, cardNo),
                grant => AddCard(grant, cardNo));
            await VerifyAsync(prep, "card", async d =>
                await _isapi.ReadCardsAsync(d, prep.EmployeeNo) is { } cards ? cards.Any(c => string.Equals(c, cardNo, StringComparison.OrdinalIgnoreCase)) : null);
            prep.Result.Ok = true;
            prep.Result.CardNo = cardNo;
            return prep.Result;
        }

        private async Task<HikEnrollResultDto> RunFaceAsync(Prepared prep)
        {
            var capture = await _isapi.CaptureFaceAsync(prep.Capture!);
            if (!capture.Ok) return Fail(prep, capture.Error);
            if (prep.RegisterAfterCapture != null && await prep.RegisterAfterCapture() is { } notRegistered) return notRegistered;

            var added = await _isapi.AddFaceByImageAsync(prep.Capture!, prep.EmployeeNo, capture.Jpeg!);
            if (!added.Ok) return Fail(prep, added.DuplicateWith != null ? await DuplicateMessageAsync("face", prep.Capture!, added.DuplicateWith) : added.Error);

            // A queued grant can only carry face *model* data, not a photo: the person is queued and the
            // HIK credential sync copies the face from an online machine once they exist on the offline one.
            await ReplicateAsync(prep, d => _isapi.AddFaceByImageAsync(d, prep.EmployeeNo, capture.Jpeg!), _ => { },
                queuedNote: "Machine offline — user queued; the face is copied by the HIK credential sync after it reconnects.", duplicateKind: "face");
            await VerifyAsync(prep, "face", async d => await _isapi.ReadFacesAsync(d, prep.EmployeeNo) is { } faces ? faces.Count > 0 : null);
            prep.Result.Ok = true;
            return prep.Result;
        }

        /// <summary>
        /// Self-check: reads the credential back from every machine it was saved on (in parallel) instead of assuming
        /// the save worked. A machine where it is missing is reported as failed; one that can't be read stays "saved,
        /// not checked". Fills VerifiedCount / TargetCount / QueuedCount and a one-line Summary.
        /// </summary>
        private async Task VerifyAsync(Prepared prep, string credential, Func<HikDeviceConnection, Task<bool?>> isThere)
        {
            var byId = new[] { prep.Capture! }.Concat(prep.Others).GroupBy(d => d.Id).ToDictionary(g => g.Key, g => g.First());
            var saved = prep.Result.Devices.Where(x => x.Ok && !x.Queued && byId.ContainsKey(x.DeviceId)).ToList();
            var checks = await Task.WhenAll(saved.Select(async x =>
            {
                try
                {
                    var found = await isThere(byId[x.DeviceId]);
                    if (found == false)
                    {
                        // Machines can need a moment to store a new face / print: check once more before calling it missing.
                        await Task.Delay(TimeSpan.FromSeconds(2));
                        found = await isThere(byId[x.DeviceId]);
                    }
                    return (Line: x, Found: found);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not read back the {Credential} of #{Emp} from {Device}", credential, prep.EmployeeNo, x.Device);
                    return (Line: x, Found: (bool?)null);
                }
            }));
            foreach (var (line, found) in checks)
            {
                line.Verified = found;
                if (found == false)
                {
                    line.Ok = false;
                    line.Error = $"The {credential} was not found on this machine after saving. Please try again.";
                }
            }

            var r = prep.Result;
            r.QueuedCount = r.Devices.Count(x => x.Queued);
            r.TargetCount = r.Devices.Count(x => !x.Queued);
            r.VerifiedCount = r.Devices.Count(x => x.Verified == true);
            var notChecked = r.Devices.Count(x => x.Ok && !x.Queued && x.Verified == null);
            var parts = new List<string> { $"Saved on {r.VerifiedCount} of {r.TargetCount} machine{(r.TargetCount == 1 ? "" : "s")}" };
            if (notChecked > 0) parts.Add($"{notChecked} could not be checked");
            if (r.QueuedCount > 0) parts.Add($"{r.QueuedCount} offline (queued)");
            r.Summary = string.Join(" · ", parts);
        }

        /// <summary>Typed card number (manual) — validated before anything is pushed to a machine.</summary>
        private static HikEnrollResultDto? ValidateCardNo(string type, HikEnrollRequest? request)
        {
            var typed = request?.CardNo?.Trim();
            if (!string.IsNullOrEmpty(typed) && !System.Text.RegularExpressions.Regex.IsMatch(typed, "^[0-9A-Za-z]{1,32}$"))
                return new HikEnrollResultDto { Type = type, Ok = false, Error = "Card number must be 1–32 letters or digits." };
            return null;
        }

        // ---- Access Status tick → block / unblock on the machines ---------------------

        /// <summary>
        /// Applies the Access Status tick to the machines for one attendant (personId) or the whole booking
        /// (personId null): untick blocks the person on the booked room's machine + every Entrance machine
        /// (credentials stay enrolled), tick unblocks. Offline machines get a queued 'block' / 'unblock'.
        /// People never enrolled on a machine are skipped — there is nothing to block.
        /// </summary>
        public async Task<HikAccessSyncResultDto> SetAccessEnabledAsync(int bookingDetailId, int? personId, bool isEnabled)
        {
            var result = new HikAccessSyncResultDto { Enabled = isEnabled };
            var people = (await _db.GetHikAttendantContextsDbAsync(bookingDetailId, personId)).ToList();
            var enrolled = people.Where(p => !string.IsNullOrWhiteSpace(p.EmployeeNo)).ToList();
            result.People = enrolled.Count;
            result.NotEnrolled = people.Count - enrolled.Count;
            result.Suspended = people.Any(p => p.IsSuspended);
            if (enrolled.Count == 0) return result;

            // While the booking is suspended for an overdue challan the machines keep everyone blocked;
            // the tick is still saved and takes effect when the suspension is lifted.
            result.Devices = await ApplyMachineAccessAsync(enrolled, p => isEnabled && !p.IsSuspended);
            return result;
        }

        /// <summary>
        /// The machine an enrolment for this booked room would capture on (the first online room machine, else the first
        /// one), with the same "no machine" / "offline" reasons the enrolment itself answers. Not checked when nobody is
        /// assigned to the room yet (the room's space code comes with its people).
        /// </summary>
        public async Task<HikRoomMachineStatusDto> GetRoomMachineAsync(int bookingDetailId)
        {
            var ctx = (await _db.GetHikAttendantContextsDbAsync(bookingDetailId, null)).FirstOrDefault();
            if (ctx == null) return new HikRoomMachineStatusDto { Checked = false };
            var (devices, roomDevices) = await ResolveBookingMachinesAsync(ctx);
            if (roomDevices.Count == 0 && ctx.IsSharedSpace) return EntranceMachineStatus(devices);
            return RoomMachineStatus(roomDevices, ctx.SpaceName);
        }

        /// <summary>
        /// Shared space without a room machine: enrolment captures on an entrance machine (pure; unit-tested). OK with the
        /// default capture machine (first online by name) and the online entrances to choose from; else why it can't start.
        /// </summary>
        public static HikRoomMachineStatusDto EntranceMachineStatus(IReadOnlyCollection<HikDeviceConnection> entrances)
        {
            var online = OnlineByName(entrances);
            var capture = online.FirstOrDefault() ?? entrances.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            return new HikRoomMachineStatusDto
            {
                Checked = true,
                EntranceOnly = true,
                DeviceId = capture?.Id,
                Name = capture?.Name,
                Online = capture?.Online == true,
                CanEnrol = capture?.Online == true,
                Reason = capture == null ? NoEntranceMessage : capture.Online ? null : EntrancesOfflineMessage(entrances),
                EntranceMachines = online.Select(d => new HikMachineOptionDto { Id = d.Id, Name = d.Name }).ToList()
            };
        }

        private const string NoEntranceMessage = "No entrance machine is set up for this location, so people on a shared space can't be enrolled yet.";
        internal const string ChooseEntranceMessage = "Choose an online entrance machine to capture on.";

        private static List<HikDeviceConnection> OnlineByName(IEnumerable<HikDeviceConnection> devices) =>
            devices.Where(d => d.Online).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Id).ToList();

        private static string EntrancesOfflineMessage(IEnumerable<HikDeviceConnection> entrances) =>
            $"The entrance machines ({string.Join(", ", entrances.Select(d => d.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase))}) are offline — " +
            "enrollment can't be captured until one of them is back online.";

        /// <summary>
        /// Shared space: the entrance to capture on — the requested one (must be one of the booking's online entrances), else the
        /// first online one by name. Returns the machine, or the failure message.
        /// </summary>
        internal static (HikDeviceConnection? Capture, string? Error) PickEntranceCapture(IReadOnlyCollection<HikDeviceConnection> entrances, int? captureDeviceId)
        {
            if (entrances.Count == 0) return (null, NoEntranceMessage);
            var online = OnlineByName(entrances);
            if (captureDeviceId is int id && id > 0)
            {
                var chosen = online.FirstOrDefault(d => d.Id == id);
                return chosen != null ? (chosen, null) : (null, ChooseEntranceMessage);
            }
            return online.Count > 0 ? (online[0], null) : (null, EntrancesOfflineMessage(entrances));
        }

        /// <summary>Status of the capture machine among the room's machines (pure; unit-tested).</summary>
        public static HikRoomMachineStatusDto RoomMachineStatus(IReadOnlyCollection<HikDeviceConnection> roomDevices, string? spaceName)
        {
            var capture = roomDevices.FirstOrDefault(d => d.Online) ?? roomDevices.FirstOrDefault();
            if (capture == null)
                return new HikRoomMachineStatusDto
                {
                    Checked = true,
                    Reason = $"No machine is linked to {(string.IsNullOrWhiteSpace(spaceName) ? "the booked room" : spaceName)}. Set the room machine's Code to the room number."
                };
            return new HikRoomMachineStatusDto
            {
                Checked = true,
                DeviceId = capture.Id,
                Name = capture.Name,
                Online = capture.Online,
                CanEnrol = capture.Online,
                Reason = capture.Online ? null : $"{capture.Name} (the booked room's machine) is offline. Enrolment can start when it is back online."
            };
        }

        /// <summary>
        /// Pushes block / unblock to the booked room's machine + every Entrance machine for each enrolled
        /// person (per-person target state). Offline machines get a queued 'block' / 'unblock'.
        /// </summary>
        private async Task<List<HikEnrollDeviceResultDto>> ApplyMachineAccessAsync(List<HikAttendantContext> enrolled, Func<HikAttendantContext, bool> allowed)
        {
            var (devices, roomDevices) = await ResolveBookingMachinesAsync(enrolled[0]);
            var roomIds = roomDevices.Select(d => d.Id).ToHashSet();

            // Per person: older queued ops (WN-032) and whether another active booking still allows them
            // through the Entrance machines (WN-034).
            var pending = new Dictionary<string, HashSet<int>>();
            var otherBookingAllows = new Dictionary<string, bool>();
            foreach (var person in enrolled)
            {
                var emp = person.EmployeeNo!;
                pending[emp] = await _db.GetHikPendingOpDeviceIdsForEmployeeDbAsync(emp);
                var others = await _db.GetHikAttendantContextsDbAsync(null, person.PersonId);
                otherBookingAllows[emp] = others.Any(o => o.BookingDetailId != person.BookingDetailId && o.AllowedOnMachines);
            }

            // Per machine: one result line, people pushed in sequence (requests are rate-limited per host).
            var lines = await Task.WhenAll(devices.Select(async device =>
            {
                var line = new HikEnrollDeviceResultDto { DeviceId = device.Id, Device = device.Name, Ok = true };
                foreach (var person in enrolled)
                {
                    var emp = person.EmployeeNo!;
                    var enable = allowed(person) || (!roomIds.Contains(device.Id) && otherBookingAllows[emp]);
                    var op = enable ? "unblock" : "block";
                    if (device.Online && !pending[emp].Contains(device.Id))
                    {
                        var r = await _isapi.SetPersonEnabledAsync(device, emp, enable);
                        if (r.Ok || r.SubStatusCode == "employeeNoNotExist") continue; // confirmed not on this machine → nothing to change
                        if (!r.Unreachable) { line.Ok = false; line.Error ??= $"{person.Name}: {r.Error}"; continue; }
                    }

                    try
                    {
                        await _db.QueueHikPendingOpDbAsync(device.Id, op, emp, "{}");
                        line.Ok = false;
                        line.Queued = true;
                        line.Error ??= device.Online
                            ? "Queued behind earlier pending changes for this machine."
                            : "Machine offline — change queued; applies when it reconnects.";
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to queue Hik {Op} for employee #{Emp} on device {Device}", op, emp, device.Id);
                        line.Ok = false;
                        line.Error ??= "Machine offline and the change could not be queued.";
                    }
                }
                return line;
            }));
            return lines.ToList();
        }

        /// <summary>
        /// The person's Machine ID. A new number continues the person's LOCATION: above the highest member number on that
        /// location's machines (I-8 people from I-8's highest, F-7 people from F-7's), skipping every number anyone already
        /// has on any machine or in WorkNest, so one number is still one person everywhere. It is then checked on the online
        /// machines; if one of them already has it, a higher number is taken instead (WN-033). Only WN_HIK_PersonMap is written.
        /// </summary>
        private async Task<string> AllocateMachineIdAsync(HikAttendantContext ctx, IReadOnlyCollection<HikDeviceConnection> devices)
        {
            if (!string.IsNullOrWhiteSpace(ctx.EmployeeNo)) return ctx.EmployeeNo!;

            var (floor, onMachines) = await MachineIdStartAsync(devices.Select(d => d.Id));
            var emp = await _db.GetOrCreateHikEmployeeNoDbAsync(ctx.PersonId, floor, onMachines);
            var targets = devices.Where(d => d.Online).ToList();

            for (var attempt = 0; attempt < 5; attempt++)
            {
                var checks = await Task.WhenAll(targets.Select(d => _isapi.PersonExistsAsync(d, emp)));
                if (!checks.Any(c => c == true)) return emp;

                _logger.LogWarning("Machine ID {Emp} is already used on a machine; allocating a higher number for person {PersonId}.", emp, ctx.PersonId);
                emp = await _db.ReallocateHikEmployeeNoDbAsync(ctx.PersonId, int.TryParse(emp, out var n) ? n : floor, onMachines);
            }
            return emp;
        }

        /// <summary>
        /// Where a new Machine ID starts, from HIK's roster cache (read only): Floor = the highest member number (below 8500)
        /// on the machines of the location(s) of <paramref name="deviceIds"/>, and every member number on any machine (taken).
        /// Machines with no location, or none given: the highest on all machines, as before.
        /// </summary>
        private async Task<(int Floor, IReadOnlyCollection<int> OnMachines)> MachineIdStartAsync(IEnumerable<int> deviceIds)
        {
            var locationOf = (await _db.GetHikDevicesAsync()).ToDictionary(d => d.Id, d => d.LocationId);
            var locations = deviceIds.Select(id => locationOf.TryGetValue(id, out var l) ? l : null)
                .Where(l => l is > 0).Select(l => l!.Value).ToHashSet();
            var floor = 0;
            var taken = new HashSet<int>();
            foreach (var (deviceId, users) in ParseRosters(await _db.GetHikDevCacheSnapshotsDbAsync()))
            {
                var counts = locations.Count == 0 || (locationOf.TryGetValue(deviceId, out var l) && l is int loc && locations.Contains(loc));
                foreach (var emp in users.Keys)
                    if (int.TryParse(emp, out var n) && n < 8500)
                    {
                        taken.Add(n);
                        if (counts && n > floor) floor = n;
                    }
            }
            return (floor, taken);
        }

        private async Task<bool> IsMultiRoomDetailSafeAsync(int bookingDetailId)
        {
            try { return await _rooms!.IsMultiRoomDetailAsync(bookingDetailId); }
            catch (Exception ex) { _logger.LogWarning(ex, "Multi-room check failed for booking detail {Detail}; enrolling on this room only", bookingDetailId); return false; }
        }

        /// <summary>
        /// The booking's machines: the booked room's machine(s) (matched by Code) + every Entrance machine.
        /// </summary>
        private async Task<(List<HikDeviceConnection> All, List<HikDeviceConnection> Room)> ResolveBookingMachinesAsync(HikAttendantContext ctx)
        {
            var allDevices = (await _db.GetHikDevicesAsync()).ToList();
            // Only machines of the booking's location (machines without a location yet count everywhere), so a
            // tenant of one branch is never put on another branch's room or entrance machines.
            var bookingLocations = await _scope.GetLocationIdsAsync(RecordKind.BookingDetail, ctx.BookingDetailId.ToString());
            var roomIds = RoomMachines(allDevices, bookingLocations, ctx.SpaceCode, ctx.SpaceName)
                .Select(d => d.Id)
                .ToList();
            var atLocation = allDevices.Where(d => AtBookingLocation(d, bookingLocations)).Select(d => d.Id).ToHashSet();
            var entranceIds = (await _db.GetHikEntranceDeviceIdsDbAsync()).Where(atLocation.Contains).ToList();
            var devices = (await _db.GetHikDeviceConnectionsDbAsync(roomIds.Concat(entranceIds))).ToList();
            return (devices, devices.Where(d => roomIds.Contains(d.Id)).ToList());
        }

        // ---- Shared flow ------------------------------------------------------------

        private const string OfflineQueuedNote = "Machine offline — queued; it will be applied automatically when the machine reconnects.";

        private sealed class Prepared
        {
            public HikEnrollResultDto Result { get; init; } = new();
            public HikEnrollResultDto? Failed { get; set; }
            public HikAttendantContext? Context { get; set; }
            public string EmployeeNo { get; set; } = string.Empty;
            public string ValidBegin { get; set; } = string.Empty;
            public string ValidEnd { get; set; } = string.Empty;
            /// <summary>Entrance machines hold one record per person for ALL their bookings (WN-034).</summary>
            public HashSet<int> EntranceIds { get; } = new();
            public string EntranceBegin { get; set; } = string.Empty;
            public string EntranceEnd { get; set; } = string.Empty;
            public bool EntranceEnabled { get; set; }
            /// <summary>Shared space without a room machine: every machine is an entrance and the capture is on one of them.</summary>
            public bool EntranceOnly { get; set; }
            /// <summary>Capture machine also has older queued ops → queue this change after them (WN-032).</summary>
            public bool RequeueCapture { get; set; }

            public (string Begin, string End, bool Enabled) RecordFor(HikDeviceConnection d) =>
                EntranceIds.Contains(d.Id)
                    ? (EntranceBegin, EntranceEnd, EntranceEnabled)
                    : (ValidBegin, ValidEnd, Context!.AllowedOnMachines);
            public HikDeviceConnection? Capture { get; set; }
            /// <summary>Online machines the person was registered on (credential is pushed live).</summary>
            public List<HikDeviceConnection> Others { get; } = new();
            /// <summary>Offline machines (credential goes to WN_HIK_PendingOps).</summary>
            public List<HikDeviceConnection> Offline { get; } = new();
            /// <summary>
            /// Attendants: puts the person on their machines. Runs only once a fingerprint / face / card has been captured,
            /// so a cancelled or failed capture never leaves a person without credentials on the machines.
            /// Returns a failure result, or null when the capture machine has the person. Null for staff (already registered).
            /// </summary>
            public Func<Task<HikEnrollResultDto?>>? RegisterAfterCapture { get; set; }
        }

        /// <summary>
        /// Loads the attendant, allocates their employee #, and makes sure they exist on every
        /// selected online machine before anything is captured. Offline machines are collected for the queue.
        /// </summary>
        private async Task<Prepared> PrepareAsync(string type, int bookingDetailId, int personId, HikEnrollRequest request)
        {
            var prep = new Prepared { Result = new HikEnrollResultDto { Type = type } };

            prep.Context = await _db.GetHikAttendantContextDbAsync(bookingDetailId, personId);
            if (prep.Context == null)
            {
                prep.Failed = Fail(prep, "This user is not assigned to the selected booked space.");
                return prep;
            }

            // Machines: the booked room's machine(s) + every Entrance machine. Capture happens only on
            // the room's machine — never on any other machine.
            var (devices, roomDevices) = await ResolveBookingMachinesAsync(prep.Context);
            // A shared space has no room machine of its own: its people are put on the location's entrance machines only
            // (entrance validity window / suspension rules) and the credential is captured on one of them.
            prep.EntranceOnly = roomDevices.Count == 0 && prep.Context.IsSharedSpace;
            if (prep.EntranceOnly)
            {
                var (capture, error) = PickEntranceCapture(devices, request?.CaptureDeviceId);
                if (capture == null)
                {
                    prep.Failed = Fail(prep, error);
                    return prep;
                }
                prep.Capture = capture;
            }
            else
            {
                if (roomDevices.Count == 0)
                {
                    prep.Failed = Fail(prep, $"No machine is linked to {prep.Context.SpaceName ?? "the booked room"}. Set the room machine's Code to the room number.");
                    return prep;
                }

                prep.Capture = roomDevices.FirstOrDefault(d => d.Online) ?? roomDevices.FirstOrDefault();
                if (prep.Capture == null || !prep.Capture.Online)
                {
                    prep.Failed = Fail(prep, $"{prep.Capture?.Name ?? "The booked room's machine"} is offline — enrollment can't be captured until it is back online.");
                    return prep;
                }
            }

            // Entrance machines: one record across all of the person's active bookings —
            // earliest start, latest end, allowed if ANY booking allows them (WN-034).
            var roomIds = roomDevices.Select(d => d.Id).ToHashSet();
            foreach (var d in devices.Where(d => !roomIds.Contains(d.Id))) prep.EntranceIds.Add(d.Id);
            var allBookings = (await _db.GetHikAttendantContextsDbAsync(null, personId)).ToList();
            if (allBookings.Count == 0) allBookings.Add(prep.Context);

            // Multi-room booking: the person's other rooms of the same booking add their room machines. Capture stays on
            // this room's machine; the sibling machines are registered after capture and get the credential copied.
            // Gated in memory first (a single-room booking has no other detail, so it never reads the rooms); a failed check counts as single-room.
            if (_rooms != null && prep.Context.BookingGuid != null
                && allBookings.Any(b => b.BookingGuid == prep.Context.BookingGuid && b.BookingDetailId != bookingDetailId)
                && await IsMultiRoomDetailSafeAsync(bookingDetailId))
            {
                var known = devices.Select(d => d.Id).ToHashSet();
                foreach (var sibling in allBookings.Where(b => b.BookingGuid == prep.Context.BookingGuid && b.BookingDetailId != bookingDetailId))
                {
                    var (_, siblingRoom) = await ResolveBookingMachinesAsync(sibling);
                    foreach (var d in siblingRoom)
                        if (known.Add(d.Id)) devices.Add(d);
                }
            }
            // Allocated only now, so a new number is checked on every machine the person will be put on, sibling rooms included.
            prep.EmployeeNo = await AllocateMachineIdAsync(prep.Context, devices);
            prep.Result.MachineId = prep.EmployeeNo;
            (prep.ValidBegin, prep.ValidEnd) = ValidityWindow(prep.Context);

            var windows = allBookings.Select(ValidityWindow).ToList();
            prep.EntranceBegin = windows.Min(w => w.Begin)!;
            prep.EntranceEnd = windows.Max(w => w.End)!;
            prep.EntranceEnabled = allBookings.Any(b => b.AllowedOnMachines);

            // Machines that are offline, or still have older queued ops for this person, are not changed live:
            // the change is queued after the older ops so the newest always wins (WN-032).
            var pending = await _db.GetHikPendingOpDeviceIdsForEmployeeDbAsync(prep.EmployeeNo);
            prep.RequeueCapture = pending.Contains(prep.Capture.Id);
            prep.Offline.AddRange(devices.Where(d => d.Id != prep.Capture.Id && (!d.Online || pending.Contains(d.Id))));
            var online = devices.Where(d => d.Online && (d.Id == prep.Capture.Id || !pending.Contains(d.Id))).ToList();

            // Nothing is written to the machines yet: the person is registered only after a successful capture.
            prep.RegisterAfterCapture = () => RegisterOnMachinesAsync(prep, online);
            return prep;
        }

        /// <summary>
        /// Multi-room booking: an enrolled person assigned to one more room is put on that room's machines (entrance machines are
        /// not touched) and their credentials are copied there. Not enrolled yet: skipped, the first enrolment covers every room.
        /// </summary>
        public async Task<HikRoomAccessResultDto> ExtendToRoomAsync(int bookingDetailId, int personId)
        {
            var ctx = await _db.GetHikAttendantContextDbAsync(bookingDetailId, personId);
            if (ctx == null || string.IsNullOrWhiteSpace(ctx.EmployeeNo)) return new HikRoomAccessResultDto { Skipped = true };

            var emp = ctx.EmployeeNo!;
            var result = new HikRoomAccessResultDto { MachineId = emp };
            var (_, room) = await ResolveBookingMachinesAsync(ctx);
            if (room.Count == 0)
            {
                // A shared space has no room machine: its people use the entrance machines, which already hold them.
                if (ctx.IsSharedSpace) { result.Ok = true; return result; }
                result.Warning = $"No machine is linked to {ctx.SpaceName ?? "the booked room"}. Set the room machine's Code to the room number.";
                return result;
            }

            var (begin, end) = ValidityWindow(ctx);
            result.Devices.AddRange(await Task.WhenAll(room.Select(d => RegisterAsync(d, emp, ctx.Name, begin, end, ctx.AllowedOnMachines, live: d.Online))));
            result.Ok = result.Devices.All(d => d.Ok || d.Queued);

            var onlineRoomIds = room.Where(d => d.Online).Select(d => d.Id).ToList();
            if (_sync != null && onlineRoomIds.Count > 0)
            {
                try
                {
                    var copy = await _sync.CopyPersonCredentialsAsync(emp, ctx.Name ?? string.Empty, onlineRoomIds);
                    result.CredentialsCopied = copy.Copied;
                    if (copy.Conflicts.Count > 0)
                        result.Warning = DuplicateFingerprintMessage(ctx.Name, copy.Conflicts);
                    else if (copy.FingerprintNeedsRecapture)
                        result.Warning = $"{ctx.Name}'s fingerprint was registered directly on a machine, and the machines cannot share it. " +
                                         "Capture the fingerprint once here (Fingerprint button): it is then saved and copied to all of their machines.";
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Copying credentials of {EmployeeNo} to the new room's machines failed; the periodic sync retries.", emp);
                    result.Warning = "Access was updated, but fingerprints could not be copied right now; they are copied automatically within a few minutes.";
                }
            }
            return result;
        }

        /// <summary>
        /// Registers the attendant on every online machine (room + entrances), right after a credential was captured.
        /// Machines that turn out to be unreachable are queued with the credential. Returns a failure result if the
        /// capture machine itself refused the person, otherwise null.
        /// </summary>
        private async Task<HikEnrollResultDto?> RegisterOnMachinesAsync(Prepared prep, List<HikDeviceConnection> online)
        {
            var captureId = prep.Capture!.Id;
            var registered = await Task.WhenAll(online.Select(async d =>
            {
                // Respect the Access Status tick and challan suspension: enrolling must not re-enable a blocked person.
                var (begin, end, enabled) = prep.RecordFor(d);
                var r = await _isapi.UpsertPersonAsync(d, prep.EmployeeNo, prep.Context.Name, begin, end, enabled);
                return (Device: d, Result: r);
            }));

            foreach (var (device, result) in registered)
            {
                if (device.Id == captureId) continue;
                if (result.Ok) prep.Others.Add(device);
                else if (result.Unreachable) prep.Offline.Add(device);
                else prep.Result.Devices.Add(new HikEnrollDeviceResultDto { DeviceId = device.Id, Device = device.Name, Ok = false, Error = result.Error });
            }

            var onCapture = registered.First(x => x.Device.Id == captureId).Result;
            if (!onCapture.Ok)
            {
                return Fail(prep, onCapture.Unreachable
                    ? $"{prep.Capture!.Name} ({(prep.EntranceOnly ? "the entrance machine" : "the booked room's machine")}) went offline before the enrollment could be saved. Please try again."
                    : $"Could not register the user on {prep.Capture!.Name}: {onCapture.Error}");
            }

            try
            {
                var cnic = string.Equals(prep.Context.IdType, "CNIC", StringComparison.OrdinalIgnoreCase)
                    ? new string(prep.Context.IdNumber.Where(char.IsDigit).ToArray())
                    : null;
                await _db.SaveHikUserCnicDbAsync(prep.EmployeeNo, prep.Context.Name, string.IsNullOrEmpty(cnic) ? null : cnic);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to save CNIC for employee #{Emp}", prep.EmployeeNo);
            }

            return null;
        }

        /// <summary>
        /// Captured on the capture machine → copy the credential to every other online machine;
        /// machines that are (or turn out to be) offline get a queued 'grant' in WN_HIK_PendingOps.
        /// </summary>
        private async Task ReplicateAsync(Prepared prep, Func<HikDeviceConnection, Task<HikIsapiResult>> push,
            Action<JsonObject> addToGrant, string queuedNote = OfflineQueuedNote, string? duplicateKind = null)
        {
            prep.Result.Devices.Insert(0, new HikEnrollDeviceResultDto { DeviceId = prep.Capture!.Id, Device = prep.Capture.Name, Ok = true });

            var copies = await Task.WhenAll(prep.Others.Select(async d => (Device: d, Result: await push(d))));
            foreach (var (device, result) in copies)
            {
                if (result.Unreachable) prep.Offline.Add(device);
                else prep.Result.Devices.Add(new HikEnrollDeviceResultDto
                {
                    DeviceId = device.Id, Device = device.Name, Ok = result.Ok,
                    // A refusal because the same finger / face is enrolled under another number is a failure, with a plain reason.
                    Error = result.DuplicateWith != null && duplicateKind != null ? await DuplicateMessageAsync(duplicateKind, device, result.DuplicateWith) : result.Error
                });
            }

            // The capture machine still has older queued ops for this person: queue this credential after them
            // too, so the replay order ends on the newest state (WN-032).
            if (prep.RequeueCapture)
            {
                try { await QueueGrantAsync(prep, prep.Capture, addToGrant); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to queue Hik grant for employee #{Emp} on capture device {Device}", prep.EmployeeNo, prep.Capture.Id); }
            }

            foreach (var device in prep.Offline)
            {
                try
                {
                    await QueueGrantAsync(prep, device, addToGrant);
                    prep.Result.Devices.Add(new HikEnrollDeviceResultDto
                    {
                        DeviceId = device.Id, Device = device.Name, Queued = true,
                        Error = device.Online ? "Queued behind earlier pending changes for this machine." : queuedNote
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to queue Hik grant for employee #{Emp} on device {Device}", prep.EmployeeNo, device.Id);
                    prep.Result.Devices.Add(new HikEnrollDeviceResultDto { DeviceId = device.Id, Device = device.Name, Error = "Machine offline and the change could not be queued." });
                }
            }
        }

        /// <summary>
        /// Writes/merges the HIK 'grant' op for an offline machine: { record, cards[], prints[], faces[] } —
        /// the payload HIK scheduler.replayPendingOps() applies when the machine is back online.
        /// </summary>
        private async Task QueueGrantAsync(Prepared prep, HikDeviceConnection device, Action<JsonObject> addToGrant)
        {
            JsonObject grant;
            var existing = await _db.GetHikPendingOpPayloadDbAsync(device.Id, "grant", prep.EmployeeNo);
            try { grant = existing != null ? JsonNode.Parse(existing) as JsonObject ?? new JsonObject() : new JsonObject(); }
            catch (JsonException) { grant = new JsonObject(); }

            var (begin, end, enabled) = prep.RecordFor(device);
            grant["record"] = new JsonObject
            {
                ["employeeNo"] = prep.EmployeeNo,
                ["name"] = prep.Context!.Name,
                ["admin"] = false,
                ["enabled"] = enabled,
                ["validBegin"] = begin,
                ["validEnd"] = end
            };
            if (grant["cards"] is not JsonArray) grant["cards"] = new JsonArray();
            if (grant["prints"] is not JsonArray) grant["prints"] = new JsonArray();
            if (grant["faces"] is not JsonArray) grant["faces"] = new JsonArray();
            addToGrant(grant);

            await _db.QueueHikPendingOpDbAsync(device.Id, "grant", prep.EmployeeNo, grant.ToJsonString());
        }

        private static void AddCard(JsonObject grant, string cardNo)
        {
            var cards = (JsonArray)grant["cards"]!;
            if (!cards.Any(c => c?.ToString() == cardNo)) cards.Add(cardNo);
        }

        private static void AddPrint(JsonObject grant, string fingerData, int fingerNo)
        {
            var prints = (JsonArray)grant["prints"]!;
            foreach (var old in prints.Where(p => p?["fingerPrintID"]?.ToString() == fingerNo.ToString()).ToList()) prints.Remove(old);
            prints.Add(new JsonObject { ["fingerData"] = fingerData, ["fingerPrintID"] = fingerNo });
        }

        /// <summary>
        /// A machine of the booking's location; machines without a location yet (and bookings without one) count
        /// everywhere.
        /// </summary>
        internal static bool AtBookingLocation(HikDeviceDto d, IReadOnlyCollection<int>? bookingLocations) =>
            d.LocationId == null || bookingLocations == null || bookingLocations.Count == 0 || bookingLocations.Contains(d.LocationId.Value);

        /// <summary>
        /// The booked room's machine(s): at the booking's location, not an Entrance machine, Code matching the room
        /// (<see cref="RoomMatches"/>). The enrolment captures on the first online one of these.
        /// </summary>
        internal static IEnumerable<HikDeviceDto> RoomMachines(IEnumerable<HikDeviceDto> devices, IReadOnlyCollection<int>? bookingLocations,
            string? spaceCode, string? spaceName) =>
            devices
                .Where(d => AtBookingLocation(d, bookingLocations))
                .Where(d => !(d.Grp ?? "").StartsWith("Entrance", StringComparison.OrdinalIgnoreCase))
                .Where(d => RoomMatches(d.Code, spaceCode, spaceName));

        /// <summary>
        /// The room machine an enrolment would capture on: the first online room machine, else the first one (offline);
        /// null when the room has no machine. Same choice as the enrolment itself (PrepareAsync).
        /// </summary>
        public static HikDeviceDto? PickRoomMachine(IEnumerable<HikDeviceDto> devices, IReadOnlyCollection<int>? bookingLocations,
            string? spaceCode, string? spaceName)
        {
            var room = RoomMachines(devices, bookingLocations, spaceCode, spaceName).ToList();
            return room.FirstOrDefault(d => d.Online == 1) ?? room.FirstOrDefault();
        }

        /// <summary>
        /// A machine belongs to the booked room when its Code equals the space code, or — as the HIK
        /// dashboard stores the room number in Code — equals the room number in the space code/name
        /// (e.g. Code "354" ↔ "Office 354").
        /// </summary>
        public static bool RoomMatches(string? deviceCode, string? spaceCode, string? spaceName)
        {
            var code = (deviceCode ?? "").Trim();
            if (code.Length == 0) return false;

            // A shared space has no room machine of its own. Checked first: "Shared Space 1" has space code "1", the same as
            // the Code of the Meeting Room 1 machine, and must not get that room's door.
            if (IsSharedName(spaceCode) || IsSharedName(spaceName)) return false;

            if (string.Equals(code, (spaceCode ?? "").Trim(), StringComparison.OrdinalIgnoreCase)) return true;

            var codeNumber = System.Text.RegularExpressions.Regex.Match(code, @"\d+").Value.TrimStart('0');
            if (codeNumber.Length == 0) return false;
            foreach (var source in new[] { spaceCode, spaceName })
            {
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(source ?? "", @"\d+"))
                    if (m.Value.TrimStart('0') == codeNumber) return true;
            }
            return false;
        }

        private static bool IsSharedName(string? s) => (s ?? "").Contains("Shared", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Terminal validity follows the booking: start → end (end-of-day when the end has no time part).
        /// </summary>
        private static (string Begin, string End) ValidityWindow(HikAttendantContext ctx)
        {
            const string fmt = "yyyy-MM-ddTHH:mm:ss";
            var begin = ctx.StartDateTime?.ToString(fmt) ?? "2020-01-01T00:00:00";

            string end;
            if (ctx.EndDateTime is DateTime e)
                end = (e.TimeOfDay == TimeSpan.Zero ? e.Date.AddDays(1).AddSeconds(-1) : e).ToString(fmt);
            else
                end = "2037-12-31T23:59:59";

            return (begin, end);
        }

        internal const string TimeoutMessage = "Nobody scanned at the machine in time. Stand at the machine and press Add again.";
        internal const string DeviceErrorMessage = "The machine did not respond. Try again in a minute, or ask the front desk.";

        /// <summary>Plain English for the machine's raw codes ("captureTimeout", "Device Error"); anything else is kept.</summary>
        internal static string? PlainEnrollError(string? error)
        {
            if (string.IsNullOrWhiteSpace(error)) return error;
            if (error.Contains("captureTimeout", StringComparison.OrdinalIgnoreCase)) return TimeoutMessage;
            if (error.Contains("Device Error", StringComparison.OrdinalIgnoreCase)) return DeviceErrorMessage;
            return error;
        }

        private HikEnrollResultDto Fail(Prepared prep, string? error)
        {
            if (!string.IsNullOrWhiteSpace(error)) _logger.LogWarning("Enrolment failed for employee #{Emp}: {Raw}", prep.EmployeeNo, error);
            prep.Result.Ok = false;
            prep.Result.Error = PlainEnrollError(error) ?? "Enrollment failed.";
            return prep.Result;
        }
    }
}
