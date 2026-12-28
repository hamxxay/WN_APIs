using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using WorkNest.Application.DTOs.Attendant;
using WorkNest.Application.DTOs.HikDevice;
using WorkNest.Application.Helpers;
using WorkNest.Application.Interfaces;

namespace WorkNest.Application.Services
{
    public class AttendantService : IAttendantService
    {
        private readonly IDbRepository _db;
        private readonly IEmailService _email;
        private readonly IHikEnrollmentService _hikEnrollment;

        private readonly ILogger<AttendantService> _logger;
        private readonly IAttendantAddedInfoRepository _addedInfo;
        private readonly IBookingRoomsRepository? _rooms;
        private readonly IBookingRoomEndRepository? _roomEnds;
        private readonly IBookingEmployeeRepository? _owners;   // the booking owner's seat (ATT_05); null = not counted

        public const string RoomEndedMessage = "This room has ended. Add the person to another room of the booking.";

        public AttendantService(IDbRepository db, IEmailService email, IHikEnrollmentService hikEnrollment, ILogger<AttendantService> logger,
            IAttendantAddedInfoRepository addedInfo, IBookingRoomsRepository? rooms = null, IBookingRoomEndRepository? roomEnds = null,
            IBookingEmployeeRepository? owners = null)
        {
            _owners = owners;
            _roomEnds = roomEnds;
            _rooms = rooms;
            _addedInfo = addedInfo;
            _logger = logger;
            _db = db;
            _email = email;
            _hikEnrollment = hikEnrollment;
        }

        internal static string CleanRawDigitsAndChars(string input) =>
            string.IsNullOrWhiteSpace(input) ? string.Empty : System.Text.RegularExpressions.Regex.Replace(input, @"[^a-zA-Z0-9]", "").Trim();

        internal static string CleanRawPhone(string input) =>
            string.IsNullOrWhiteSpace(input) ? string.Empty : System.Text.RegularExpressions.Regex.Replace(input, @"[^\d]", "").Trim();

        private static string NormalizeName(string input) =>
            string.Join(' ', (input ?? string.Empty).Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));

        /// <summary>Last 10 digits, so 03001234567, +92 300 1234567 and 923001234567 compare equal.</summary>
        private static string PhoneKey(string input)
        {
            var digits = CleanRawPhone(input);
            return digits.Length > 10 ? digits[^10..] : digits;
        }

        /// <summary>
        /// Matches what an app user entered against the attendants added to bookings in Sales.
        /// At least two of name, email, CNIC/passport and phone must match the same person, and one of them
        /// must be CNIC or email (name and phone alone are too easy for a colleague to know).
        /// </summary>
        public async Task<MobileAccessVerifyResult> VerifyMobileAccessAsync(MobileAccessVerifyRequest request)
        {
            const string noMatch = "These details don't match any access user on a booking. Check them with your company admin or reception.";
            var name = NormalizeName(request.Name);
            var email = (request.Email ?? "").Trim().ToLowerInvariant();
            var cnic = CleanRawDigitsAndChars(request.Cnic).ToUpperInvariant();
            var phone = PhoneKey(request.Phone);
            if (new[] { name, email, cnic, phone }.Count(v => v.Length > 0) < 2 || (email.Length == 0 && cnic.Length == 0))
                return new MobileAccessVerifyResult { Message = "Enter at least two of name, email, CNIC and phone, including your CNIC or email." };

            var candidates = await _db.GetActiveAttendantAssignmentCandidatesDbAsync(email, cnic, phone, name);

            bool EmailMatches(IDictionary<string, object?> r) =>
                email.Length > 0 && (r["Email"]?.ToString() ?? "").Trim().ToLowerInvariant() == email;
            bool CnicMatches(IDictionary<string, object?> r) =>
                cnic.Length > 0 && CleanRawDigitsAndChars(r["IdNumber"]?.ToString() ?? "").ToUpperInvariant() == cnic;
            // 0 unless CNIC or email matches; otherwise the number of matching fields.
            int Score(IDictionary<string, object?> r)
            {
                bool strong = EmailMatches(r) || CnicMatches(r);
                if (!strong) return 0;
                return (EmailMatches(r) ? 1 : 0) + (CnicMatches(r) ? 1 : 0)
                     + (name.Length > 0 && NormalizeName(r["Name"]?.ToString() ?? "") == name ? 1 : 0)
                     + (phone.Length > 0 && PhoneKey(r["Phone"]?.ToString() ?? "") == phone ? 1 : 0);
            }

            var people = candidates
                .GroupBy(r => Convert.ToInt32(r["PersonId"]))
                .Select(g => new { Rows = g.ToList(), Score = Score(g.First()) })
                .Where(p => p.Score >= 2)
                .ToList();
            if (people.Count == 0)
                return await VerifyBookingOwnerAsync(email, Score) ?? new MobileAccessVerifyResult { Message = noMatch };

            int best = people.Max(p => p.Score);
            var top = people.Where(p => p.Score == best).ToList();
            if (top.Count > 1)
                return new MobileAccessVerifyResult { Message = "These details match more than one person. Enter all four: name, email, CNIC and phone." };

            var rows = top[0].Rows;
            var spaces = rows
                .GroupBy(r => Convert.ToInt32(r["BookingDetailId"]))
                .Select(g => new MobileAccessSpaceDto
                {
                    BookingDetailId = g.Key,
                    SpaceName = g.First()["SpaceName"]?.ToString() ?? "",
                    IsEnabled = g.Any(r => Convert.ToBoolean(r["IsEnabled"]))
                })
                .ToList();
            bool canOpen = spaces.Any(sp => sp.IsEnabled);

            return new MobileAccessVerifyResult
            {
                Matched = true,
                CanOpenDoor = canOpen,
                Message = canOpen ? "Access verified." : "Your access is currently disabled. Contact your company admin or reception.",
                PersonGuid = rows[0]["PersonGuid"] is Guid g ? g : (Guid.TryParse(rows[0]["PersonGuid"]?.ToString(), out var pg) ? pg : null),
                Name = rows[0]["Name"]?.ToString(),
                Spaces = spaces,
                PersonId = Convert.ToInt32(rows[0]["PersonId"]),
                PersonEmail = (rows[0]["Email"]?.ToString() ?? "").Trim()
            };
        }

        /// <summary>
        /// The customer who made the booking is not an access user, but may open their own rooms with the app's Unlock
        /// button (no fingerprint / face / machine enrolment). Same matching rule as access users; the customer's
        /// email is the lookup key, so it must be entered. Null when the details are not a booking owner's.
        /// </summary>
        private async Task<MobileAccessVerifyResult?> VerifyBookingOwnerAsync(string email, Func<IDictionary<string, object?>, int> score)
        {
            if (email.Length == 0) return null;
            var rows = (await _db.GetMobileOwnerRoomsDbAsync(email)).ToList();
            if (rows.Count == 0 || score(rows[0]) < 2) return null;

            var rooms = rows
                .GroupBy(r => Convert.ToInt32(r["BookingDetailId"]))
                .Select(g => g.First())
                .Select(r => new HikAttendantContext
                {
                    PersonId = 0,
                    BookingDetailId = Convert.ToInt32(r["BookingDetailId"]),
                    Name = r["Name"]?.ToString() ?? "",
                    Email = (r["Email"]?.ToString() ?? "").Trim(),
                    IdNumber = r["IdNumber"]?.ToString() ?? "",
                    StartDateTime = r["StartDateTime"] as DateTime?,
                    EndDateTime = r["EndDateTime"] as DateTime?,
                    SpaceCode = r["SpaceCode"]?.ToString(),
                    SpaceName = r["SpaceName"]?.ToString(),
                    SpaceCategory = r["SpaceCategory"]?.ToString(),
                    SpaceTypeName = r["SpaceTypeName"]?.ToString(),
                    SpaceTypeCategory = r["SpaceTypeCategory"]?.ToString(),
                    BookingGuid = r["BookingGuid"] is Guid bg ? bg : (Guid.TryParse(r["BookingGuid"]?.ToString(), out var pg) ? pg : null),
                    IsSuspended = Convert.ToBoolean(r["IsSuspended"]),
                    IsEnabled = true
                })
                .ToList();

            return new MobileAccessVerifyResult
            {
                Matched = true,
                CanOpenDoor = true,
                IsOwner = true,
                Message = "Access verified.",
                Name = rooms[0].Name,
                PersonEmail = rooms[0].Email,
                OwnerRooms = rooms,
                Spaces = rooms.Select(r => new MobileAccessSpaceDto { BookingDetailId = r.BookingDetailId, SpaceName = r.SpaceName ?? "", IsEnabled = true }).ToList()
            };
        }

        public async Task<(int PersonId, Guid PersonGuid)> AddAttendantAsync(CreateAttendantRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.Name)) throw new ArgumentException("Name is required.");
            if (string.IsNullOrWhiteSpace(request.Email)) throw new ArgumentException("Email is required.");
            if (string.IsNullOrWhiteSpace(request.Phone)) throw new ArgumentException("Phone is required.");
            if (!Phone.IsValid(request.Phone)) throw new ArgumentException(Phone.ErrorMessage);
            if (string.IsNullOrWhiteSpace(request.IdNumber)) throw new ArgumentException("CNIC/Passport IdNumber is required.");

            request.IdType = request.IdType?.ToUpperInvariant() == "PASSPORT" ? "Passport" : "CNIC";
            if (request.IdType == "CNIC" && !Cnic.IsValid(request.IdNumber)) throw new ArgumentException(Cnic.ErrorMessage);

            var cleanName = request.Name.Trim();
            var cleanEmail = request.Email.Trim().ToLowerInvariant();
            var cleanPhone = CleanRawPhone(request.Phone);
            var cleanIdNumber = CleanRawDigitsAndChars(request.IdNumber);

            return await _db.AddAttendantSpAsync(
                cleanName,
                cleanEmail,
                cleanPhone,
                request.IdType,
                cleanIdNumber,
                request.CustomerId
            );
        }

        public async Task UpdateAttendantAsync(int personId, UpdateAttendantRequest request)
        {
            if (personId <= 0) throw new ArgumentException("Invalid PersonId.");
            if (string.IsNullOrWhiteSpace(request.Name)) throw new ArgumentException("Name is required.");
            if (string.IsNullOrWhiteSpace(request.Email)) throw new ArgumentException("Email is required.");
            if (string.IsNullOrWhiteSpace(request.Phone)) throw new ArgumentException("Phone is required.");
            if (!Phone.IsValid(request.Phone)) throw new ArgumentException(Phone.ErrorMessage);

            var cleanName = request.Name.Trim();
            var cleanEmail = request.Email.Trim().ToLowerInvariant();
            var cleanPhone = CleanRawPhone(request.Phone);

            await _db.UpdatePersonAsync(personId, cleanName, cleanEmail, cleanPhone);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetCustomerAttendantsAsync(int customerId)
        {
            return await _db.GetCustomerAttendantsDbAsync(customerId);
        }

        public async Task<IEnumerable<BookingAttendantDetailDto>> GetBookingAttendantsAsync(int bookingDetailId)
        {
            var rows = await _db.GetBookingAttendantsDbAsync(bookingDetailId);
            var list = new List<BookingAttendantDetailDto>();

            foreach (var r in rows)
            {
                list.Add(new BookingAttendantDetailDto
                {
                    Id = r.ContainsKey("Id") && r["Id"] != null ? Convert.ToInt32(r["Id"]) : 0,
                    BookingDetailId = r.ContainsKey("BookingDetailId") && r["BookingDetailId"] != null ? Convert.ToInt32(r["BookingDetailId"]) : 0,
                    PersonId = r.ContainsKey("PersonId") && r["PersonId"] != null ? Convert.ToInt32(r["PersonId"]) : 0,
                    PersonGuid = r.ContainsKey("PersonGuid") && r["PersonGuid"] is Guid g ? g : Guid.Empty,
                    CustomerId = r.ContainsKey("CustomerId") && r["CustomerId"] != null ? Convert.ToInt32(r["CustomerId"]) : 0,
                    Name = r.ContainsKey("Name") ? Convert.ToString(r["Name"]) ?? "" : "",
                    Email = r.ContainsKey("Email") ? Convert.ToString(r["Email"]) ?? "" : "",
                    Phone = r.ContainsKey("Phone") ? Convert.ToString(r["Phone"]) ?? "" : "",
                    IdType = r.ContainsKey("IdType") ? Convert.ToString(r["IdType"]) ?? "" : "",
                    IdNumber = r.ContainsKey("IdNumber") ? Convert.ToString(r["IdNumber"]) ?? "" : "",
                    AssignedFrom = r.ContainsKey("AssignedFrom") && r["AssignedFrom"] != null ? Convert.ToDateTime(r["AssignedFrom"]) : DateTime.MinValue,
                    AssignedTo = r.ContainsKey("AssignedTo") && r["AssignedTo"] != null ? Convert.ToDateTime(r["AssignedTo"]) : null,
                    IsEnabled = r.ContainsKey("IsEnabled") && r["IsEnabled"] != null ? Convert.ToBoolean(r["IsEnabled"]) : true,
                    IsOverCapacity = r.ContainsKey("IsOverCapacity") && r["IsOverCapacity"] != null ? Convert.ToBoolean(r["IsOverCapacity"]) : false,
                    ExcessSeatCount = r.ContainsKey("ExcessSeatCount") && r["ExcessSeatCount"] != null ? Convert.ToInt32(r["ExcessSeatCount"]) : 0,
                    SurchargeApplied = r.ContainsKey("SurchargeApplied") && r["SurchargeApplied"] != null ? Convert.ToDecimal(r["SurchargeApplied"]) : null,
                    MachineId = r.ContainsKey("MachineId") ? Convert.ToString(r["MachineId"]) : null,
                    HikPendingOps = r.ContainsKey("HikPendingOps") && r["HikPendingOps"] != null ? Convert.ToInt32(r["HikPendingOps"]) : 0
                });
            }

            // App verification (Access Request in the mobile app) for each user, shown on the web.
            var app = await _db.GetMobileAccessVerificationsDbAsync(list.Select(x => x.PersonId));
            foreach (var a in list)
                if (app.TryGetValue(a.PersonId, out var v)) a.AppAccess = v;

            // Enrolment chips and who added each person: additive, never fails the list.
            try
            {
                var rosters = list.Any(x => !string.IsNullOrWhiteSpace(x.MachineId))
                    ? HikEnrollmentService.ParseRosters(await _db.GetHikDevCacheSnapshotsDbAsync())
                    : new Dictionary<int, Dictionary<string, System.Text.Json.Nodes.JsonNode>>();
                ApplyEnrolmentAndProvenance(list, rosters, await _addedInfo.GetAsync(bookingDetailId));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Enrolment status / added-by of booking detail {BookingDetailId} could not be read", bookingDetailId);
            }

            return list;
        }

        /// <summary>Fills fingerprint / face / card (same source as the customer Employees chips) and addedOn / addedBy.</summary>
        public static void ApplyEnrolmentAndProvenance(IEnumerable<BookingAttendantDetailDto> list,
            Dictionary<int, Dictionary<string, System.Text.Json.Nodes.JsonNode>> rosters, IEnumerable<AttendantAddedInfo> info)
        {
            var byPerson = info.GroupBy(i => i.PersonId).ToDictionary(g => g.Key, g => g.First());
            foreach (var a in list)
            {
                var acc = BookingEmployeeService.CredentialsOn(rosters, a.MachineId);
                a.Fingerprint = acc.Fingerprint; a.Face = acc.Face; a.Card = acc.Card;
                if (!byPerson.TryGetValue(a.PersonId, out var i)) continue;
                var who = string.IsNullOrWhiteSpace(i.ByEmail) ? "" : " " + i.ByEmail!.Trim();
                a.AddedBy = (i.ByCustomer ? "Customer" : "Staff") + who;
                a.AddedOn = i.On;
            }
        }

        public async Task<AttendantCapacityCheckDto> CheckCapacityBeforeAssignAsync(int bookingDetailId, int? personId = null)
        {
            var summary = await _db.GetBookingDetailSummaryDbAsync(bookingDetailId);
            if (summary == null)
            {
                throw new KeyNotFoundException($"Booking detail #{bookingDetailId} not found.");
            }

            var spaceName = summary.ContainsKey("SpaceName") ? Convert.ToString(summary["SpaceName"]) ?? "Space" : "Space";
            var spaceCategory = summary.ContainsKey("SpaceCategory") ? Convert.ToString(summary["SpaceCategory"]) ?? "" : "";
            var capacity = summary.ContainsKey("Capacity") && summary["Capacity"] != null ? Convert.ToInt32(summary["Capacity"]) : 1;
            if (capacity <= 0) capacity = 1;

            var currentActive = summary.ContainsKey("CurrentActiveAttendants") && summary["CurrentActiveAttendants"] != null ? Convert.ToInt32(summary["CurrentActiveAttendants"]) : 0;
            var seats = await BookingSeatStateAsync(bookingDetailId, capacity, personId);
            int bookingSeats, bookingUsed;
            bool onBooking;
            if (seats != null) // several rooms: one seat per person for the booking
            {
                currentActive = seats.RoomUsed;
                (bookingSeats, bookingUsed, onBooking) = (seats.Seats, seats.Used, seats.HasSeat);
            }
            else
            {
                currentActive = await WithOwnerSeatAsync(bookingDetailId, currentActive);
                (bookingSeats, bookingUsed) = (capacity, currentActive);
                onBooking = personId != null && _owners != null && (await _owners.GetOwnerAsync(null, bookingDetailId))?.PersonId == personId;
            }
            var spacePrice = summary.ContainsKey("SpacePrice") && summary["SpacePrice"] != null ? Convert.ToDecimal(summary["SpacePrice"]) : (decimal?)null;
            
            decimal seatPrice;
            if (spacePrice.HasValue && spacePrice.Value > 0)
            {
                seatPrice = spacePrice.Value;
            }
            else
            {
                var rentAmount = summary.ContainsKey("RentAmount") && summary["RentAmount"] != null ? Convert.ToDecimal(summary["RentAmount"]) : 
                                 summary.ContainsKey("Amount") && summary["Amount"] != null ? Convert.ToDecimal(summary["Amount"]) : 0m;
                seatPrice = capacity > 0 ? (rentAmount / capacity) : rentAmount;
            }

            bool allowsOverCapacity = !(spaceCategory.IndexOf("Meeting", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                        spaceCategory.IndexOf("Shared", StringComparison.OrdinalIgnoreCase) >= 0);

            bool wouldExceed = !onBooking && (currentActive + 1 > capacity || bookingUsed + 1 > bookingSeats);
            // Charged only when the booking's people go over the booking's seats.
            int excess = onBooking ? 0 : Math.Max(0, bookingUsed + 1 - bookingSeats);
            decimal estimatedSurcharge = excess * 0.5m * seatPrice;
            decimal subTotal = Math.Round(estimatedSurcharge, 2);
            decimal supportRate = 10.00m;
            decimal supportChargeAmount = Math.Round(subTotal * (supportRate / 100.0m), 2);
            decimal taxRate = 16.00m;
            decimal taxAmount = Math.Round(supportChargeAmount * (taxRate / 100.0m), 2);
            decimal grandTotal = subTotal + taxAmount;

            return new AttendantCapacityCheckDto
            {
                BookingDetailId = bookingDetailId,
                SpaceName = spaceName,
                SpaceCategory = spaceCategory,
                RoomCapacity = capacity,
                CurrentActiveAttendants = currentActive,
                WouldExceedCapacity = wouldExceed,
                BookingSeats = bookingSeats,
                BookingUsed = bookingUsed,
                AlreadyOnBooking = onBooking,
                AllowsOverCapacity = allowsOverCapacity,
                ExcessSeatCount = excess,
                SeatPrice = Math.Round(seatPrice, 2),
                EstimatedSurcharge = subTotal,
                SubTotal = subTotal,
                SupportChargePercentage = supportRate,
                SupportChargeAmount = supportChargeAmount,
                TaxPercentage = taxRate,
                TaxAmount = taxAmount,
                GrandTotal = grandTotal
            };
        }

        public Task<int> RequestOverCapacityAsync(int bookingDetailId, int personId, int customerId, string requestedByEmail) =>
            _db.CreateCapacityRequestDbAsync(bookingDetailId, personId, customerId, requestedByEmail, DateTime.UtcNow);

        public Task<List<IDictionary<string, object?>>> GetCapacityRequestsAsync(string? status, int? bookingDetailId, IReadOnlyCollection<int>? locationIds) =>
            _db.GetCapacityRequestsDbAsync(status, bookingDetailId, locationIds);

        public Task<IDictionary<string, object?>?> GetCapacityRequestAsync(int id) => _db.GetCapacityRequestDbAsync(id);

        public async Task<IDictionary<string, object?>> ApproveCapacityRequestAsync(int id, string decidedByEmail)
        {
            var req = await _db.GetCapacityRequestDbAsync(id) ?? throw new KeyNotFoundException("Request not found.");
            // Claim the request first so two admins can't approve (and assign) it twice.
            if (!await _db.DecideCapacityRequestDbAsync(id, "Approved", decidedByEmail, null, DateTime.UtcNow))
                throw new InvalidOperationException("This request has already been handled.");
            try
            {
                return await AssignAttendantToBookingAsync(new AssignBookingAttendantRequest
                {
                    BookingDetailId = Convert.ToInt32(req["BookingDetailId"]),
                    PersonId = Convert.ToInt32(req["PersonId"]),
                    CustomerId = Convert.ToInt32(req["CustomerId"]),
                });
            }
            catch
            {
                await _db.ReopenCapacityRequestDbAsync(id); // nothing was assigned: leave it for another try
                throw;
            }
        }

        public Task<bool> CloseCapacityRequestAsync(int id, string status, string decidedByEmail, string? note) =>
            _db.DecideCapacityRequestDbAsync(id, status, decidedByEmail, note, DateTime.UtcNow);

        public async Task<IDictionary<string, object?>> AssignAttendantToBookingAsync(AssignBookingAttendantRequest request, bool allowOverCapacity = true)
        {
            // End room (MRQ_51): nobody joins a room that has ended (the capacity-request approval comes through here too).
            if (_roomEnds != null && await _roomEnds.IsSetUpAsync() && await _roomEnds.IsRoomEndedAsync(request.BookingDetailId))
                throw new InvalidOperationException(RoomEndedMessage);

            var capCheck = await CheckCapacityBeforeAssignAsync(request.BookingDetailId, request.PersonId);
            if (capCheck.WouldExceedCapacity && !capCheck.AllowsOverCapacity)
            {
                throw new InvalidOperationException($"Over-capacity assignment is strictly not allowed for {capCheck.SpaceCategory} ({capCheck.SpaceName}). Capacity limit is {capCheck.RoomCapacity}.");
            }

            var result = await _db.AssignAttendantToBookingSpAsync(
                request.BookingDetailId,
                request.PersonId,
                request.CustomerId,
                request.AssignedFrom,
                allowOverCapacity
            );

            // Automatically create Custom Invoice & send Email if assignment is over-capacity
            if (result != null && result.ContainsKey("IsOverCapacity") && Convert.ToBoolean(result["IsOverCapacity"]))
            {
                var surcharge = result.ContainsKey("SurchargeApplied") && result["SurchargeApplied"] != null ? Convert.ToDecimal(result["SurchargeApplied"]) : 0m;
                var excessSeats = result.ContainsKey("ExcessSeatCount") && result["ExcessSeatCount"] != null ? Convert.ToInt32(result["ExcessSeatCount"]) : 1;

                if (surcharge > 0)
                {
                    try
                    {
                        var invResult = await _db.CreateSurchargeInvoiceSpAsync(request.BookingDetailId, request.PersonId, request.CustomerId, surcharge, excessSeats);
                        
                        if (invResult != null && invResult.ContainsKey("TargetEmail"))
                        {
                            var targetEmail = Convert.ToString(invResult["TargetEmail"]) ?? "";
                            var customerName = Convert.ToString(invResult["CustomerName"]) ?? "Valued Customer";
                            var invoiceNum = Convert.ToString(invResult["InvoiceNumber"]) ?? "INV-SUR-000";
                            var attName = Convert.ToString(invResult["AttendantName"]) ?? "";
                            var attIdNum = Convert.ToString(invResult["AttendantIdNumber"]) ?? "";
                            var spaceName = Convert.ToString(invResult["SpaceName"]) ?? "Workspace";
                            var customerAddress = invResult.ContainsKey("CustomerAddress") ? Convert.ToString(invResult["CustomerAddress"]) : "";
                            var subTotalVal = invResult.ContainsKey("SubTotal") && invResult["SubTotal"] != null ? Convert.ToDecimal(invResult["SubTotal"]) : surcharge;
                            var taxRateVal = invResult.ContainsKey("TaxRate") && invResult["TaxRate"] != null ? Convert.ToDecimal(invResult["TaxRate"]) : 16.00m;
                            decimal fallbackSupport = excessSeats > 0 ? (2000.00m * excessSeats) : Math.Round(subTotalVal * 0.10m, 2);
                            var taxTotalVal = invResult.ContainsKey("TaxTotal") && invResult["TaxTotal"] != null ? Convert.ToDecimal(invResult["TaxTotal"]) : Math.Round(fallbackSupport * (taxRateVal / 100m), 2);
                            var grandTotalVal = invResult.ContainsKey("GrandTotal") && invResult["GrandTotal"] != null ? Convert.ToDecimal(invResult["GrandTotal"]) : (subTotalVal + taxTotalVal);
                            DateTime? billingStart = invResult.ContainsKey("BillingPeriodStart") && invResult["BillingPeriodStart"] != null ? Convert.ToDateTime(invResult["BillingPeriodStart"]) : (DateTime?)null;
                            DateTime? billingEnd = invResult.ContainsKey("BillingPeriodEnd") && invResult["BillingPeriodEnd"] != null ? Convert.ToDateTime(invResult["BillingPeriodEnd"]) : (DateTime?)null;

                            if (!string.IsNullOrWhiteSpace(targetEmail))
                            {
                                _ = Task.Run(async () =>
                                {
                                    try
                                    {
                                    await _email.SendAttendantSurchargeInvoiceEmailAsync(
                                        targetEmail,
                                        customerName,
                                        invoiceNum,
                                        attName,
                                        attIdNum,
                                        spaceName,
                                        excessSeats,
                                        subTotalVal,
                                        taxTotalVal,
                                        grandTotalVal,
                                        customerAddress ?? "",
                                        billingStart,
                                        billingEnd
                                    );
                                    }
                                    catch (Exception ex)
                                    {
                                        // The invoice exists; only the email failed. It can be re-sent from Invoices.
                                        _logger.LogError(ex, "Surcharge invoice {InvoiceNumber} was created but its email to {Email} failed", invoiceNum, targetEmail);
                                    }
                                });
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        // The attendant stays assigned, but the surcharge invoice is missing: log it and tell the screen.
                        _logger.LogError(ex, "Surcharge invoice failed for booking detail {BookingDetailId}, person {PersonId}, amount {Surcharge}",
                            request.BookingDetailId, request.PersonId, surcharge);
                        if (result != null)
                            result["SurchargeInvoiceError"] = "The attendant was added, but the surcharge invoice could not be created. Please create it from Invoices.";
                    }
                }
            }

            result ??= new Dictionary<string, object?>();

            // A room of a multi-room booking: an already enrolled person also needs this room's door machines.
            // The assignment is already saved: nothing here may fail it, including the multi-room check itself.
            if (_rooms != null)
            {
                try
                {
                    if (await _rooms.IsMultiRoomDetailAsync(request.BookingDetailId))
                        result["RoomAccess"] = await _hikEnrollment.ExtendToRoomAsync(request.BookingDetailId, request.PersonId);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Door access for the new room failed for booking detail {BookingDetailId}, person {PersonId}", request.BookingDetailId, request.PersonId);
                    result["RoomAccess"] = new HikRoomAccessResultDto { Warning = "The attendant was added, but their door access for this room could not be set up. Enrol them again on this room." };
                }
            }
            return result;
        }

        public async Task SoftRemoveAttendantFromBookingAsync(int bookingDetailId, int personId)
        {
            await _db.SoftRemoveAttendantFromBookingDbAsync(bookingDetailId, personId);
        }

        public async Task<HikAccessSyncResultDto> RemoveAttendantAndRevokeAccessAsync(int bookingDetailId, int personId)
        {
            // Machines first: once the assignment has ended the person is no longer found on the booking.
            HikAccessSyncResultDto machines;
            try
            {
                machines = await _hikEnrollment.SetAccessEnabledAsync(bookingDetailId, personId, false);
            }
            catch (Exception ex)
            {
                // The removal still goes ahead (access status off, assignment ended); the error is logged for follow-up.
                _logger.LogError(ex, "Blocking person {PersonId} on the machines of booking detail {BookingDetailId} failed", personId, bookingDetailId);
                machines = new HikAccessSyncResultDto { Enabled = false, Error = "The door machines could not be updated right away." };
            }
            await _db.SoftRemoveAttendantFromBookingDbAsync(bookingDetailId, personId);
            return machines;
        }

        public async Task<int> ToggleAccessStatusAsync(ToggleAccessStatusRequest request)
        {
            return await _db.ToggleAccessStatusSpAsync(
                request.BookingDetailId,
                request.CustomerId,
                request.PersonId,
                request.IsEnabled
            );
        }

        public async Task<IEnumerable<AccessStatusExportDto>> GetAccessStatusExportAsync()
        {
            var rows = await _db.GetAccessStatusExportDbAsync();
            return rows.Select(r => new AccessStatusExportDto
            {
                PersonGuid = r.ContainsKey("PersonGuid") && r["PersonGuid"] is Guid g ? g : Guid.Empty,
                Name = r.ContainsKey("Name") ? Convert.ToString(r["Name"]) ?? "" : "",
                Phone = r.ContainsKey("Phone") ? Convert.ToString(r["Phone"]) ?? "" : "",
                Email = r.ContainsKey("Email") ? Convert.ToString(r["Email"]) ?? "" : "",
                IsEnabled = r.ContainsKey("IsEnabled") && r["IsEnabled"] != null && Convert.ToBoolean(r["IsEnabled"]),
                BookingDetailId = r.ContainsKey("BookingDetailId") && r["BookingDetailId"] != null ? Convert.ToInt32(r["BookingDetailId"]) : 0,
                CustomerId = r.ContainsKey("CustomerId") && r["CustomerId"] != null ? Convert.ToInt32(r["CustomerId"]) : 0
            });
        }

        public async Task<IEnumerable<CustomerActiveSpaceDto>> GetCustomerActiveSpacesAsync(int customerId)
        {
            var rows = await _db.GetCustomerActiveSpacesDbAsync(customerId);
            var spaces = rows.Select(r => new CustomerActiveSpaceDto
            {
                BookingDetailId = r.ContainsKey("BookingDetailId") && r["BookingDetailId"] != null ? Convert.ToInt32(r["BookingDetailId"]) : 0,
                BookingGuid = r.ContainsKey("BookingGuid") ? Convert.ToString(r["BookingGuid"]) ?? "" : "",
                SpaceName = r.ContainsKey("SpaceName") ? Convert.ToString(r["SpaceName"]) ?? "" : "",
                SpaceCode = r.ContainsKey("SpaceCode") ? Convert.ToString(r["SpaceCode"]) ?? "" : "",
                SpaceCategory = r.ContainsKey("SpaceCategory") ? Convert.ToString(r["SpaceCategory"]) ?? "" : "",
                StartDateTime = r.ContainsKey("StartDateTime") && r["StartDateTime"] != null ? Convert.ToDateTime(r["StartDateTime"]) : null,
                EndDateTime = r.ContainsKey("EndDateTime") && r["EndDateTime"] != null ? Convert.ToDateTime(r["EndDateTime"]) : null,
                Capacity = r.ContainsKey("Capacity") && r["Capacity"] != null ? Convert.ToInt32(r["Capacity"]) : 1,
                ActiveAttendantsCount = r.ContainsKey("ActiveAttendantsCount") && r["ActiveAttendantsCount"] != null ? Convert.ToInt32(r["ActiveAttendantsCount"]) : 0
            }).ToList();
            foreach (var space in spaces)
                space.ActiveAttendantsCount = (await BookingSeatStateAsync(space.BookingDetailId, space.Capacity, null))?.RoomUsed
                    ?? await WithOwnerSeatAsync(space.BookingDetailId, space.ActiveAttendantsCount);
            return spaces;
        }

        private sealed record SeatState(int RoomUsed, int Seats, int Used, bool HasSeat);

        /// <summary>
        /// The seats of a booking with several Active rooms, seen from one of them (<see cref="BookingSeats"/>).
        /// Null = one room only: that room's people are the booking's people.
        /// </summary>
        private async Task<SeatState?> BookingSeatStateAsync(int bookingDetailId, int roomCapacity, int? personId)
        {
            if (_owners == null || _rooms == null) return null;
            var owner = await _owners.GetOwnerAsync(null, bookingDetailId);
            if (owner == null) return null;
            var info = await _rooms.GetRoomsAsync(owner.BookingId);
            var ids = info?.Rooms.Where(x => string.Equals(x.RoomStatus, "Active", StringComparison.OrdinalIgnoreCase))
                .Select(x => x.BookingDetailId).ToList();
            if (ids is not { Count: >= 2 } || !ids.Contains(bookingDetailId)) return null;

            var rows = new List<BookingSeats.Row>();
            var total = 0;
            foreach (var id in ids)
            {
                foreach (var r in await _db.GetBookingAttendantsDbAsync(id))
                    if (r.TryGetValue("PersonId", out var p) && p != null)
                        rows.Add(new BookingSeats.Row(id, Convert.ToInt32(p), r.TryGetValue("Id", out var n) && n != null ? Convert.ToInt32(n) : 0));
                var capacity = roomCapacity;
                if (id != bookingDetailId)
                {
                    var other = await _db.GetBookingDetailSummaryDbAsync(id);
                    capacity = other != null && other.TryGetValue("Capacity", out var c) && c != null ? Convert.ToInt32(c) : 1;
                }
                total += Math.Max(1, capacity);
            }
            var seats = new BookingSeats(rows, null, owner.PersonId, ids.Min());
            return new SeatState(seats.Used(bookingDetailId), total, seats.TotalUsed, personId is int who && seats.HasSeat(who));
        }

        /// <summary>
        /// People on a booked space counted with the owner's seat: the owner counts once per booking, on the single room
        /// or the active room with the lowest BookingDetailId (their own assignment row, wherever it is, is not counted twice).
        /// </summary>
        private async Task<int> WithOwnerSeatAsync(int bookingDetailId, int people)
        {
            if (_owners == null) return people;
            var owner = await _owners.GetOwnerAsync(null, bookingDetailId);
            if (owner == null) return people;
            if (owner.PersonId is int id && (await _db.GetBookingAttendantsDbAsync(bookingDetailId)).Any(r => r.TryGetValue("PersonId", out var p) && p != null && Convert.ToInt32(p) == id))
                people--;
            var info = _rooms == null ? null : await _rooms.GetRoomsAsync(owner.BookingId);
            var active = info?.Rooms.Where(x => string.Equals(x.RoomStatus, "Active", StringComparison.OrdinalIgnoreCase)).ToList();
            return active is not { Count: > 0 } || active.Min(x => x.BookingDetailId) == bookingDetailId ? people + 1 : people;
        }
    }
}
