using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace WorkNest.Application.DTOs.Attendant
{
    // Customer "Employees" on a booking (website My Bookings + app). A customer-added employee is a Pending request
    // (WN_BookingEmployeeRequests) until a sales executive checks their CNIC at the branch; then they are a booking
    // attendant like any other (WN_BookingAttendants), the people on the CMS Attendants & Access page.

    /// <summary>Body of POST api/booking/my/{bookingId}/employees.</summary>
    public class AddBookingEmployeeRequest
    {
        /// <summary>"new" (create a person) or "existing" (one of savedEmployees).</summary>
        public string? Mode { get; set; }
        public string? FullName { get; set; }
        public string? Email { get; set; }
        public string? Phone { get; set; }
        /// <summary>CNIC or Passport.</summary>
        public string? IdType { get; set; }
        public string? IdNumber { get; set; }
        /// <summary>Mode "existing": the person to add.</summary>
        public int? PersonId { get; set; }
    }

    /// <summary>Body of PUT api/booking/my/{bookingId}/employees/{personId}/email.</summary>
    public class SetBookingEmployeeEmailRequest
    {
        public string? Email { get; set; }
    }

    /// <summary>One line of GET api/booking/{bookingId}/employee-history (CMS).</summary>
    public class BookingEmployeeHistoryItemDto
    {
        /// <summary>ISO date-time, Pakistan time (+05:00).</summary>
        public string At { get; set; } = string.Empty;
        public int PersonId { get; set; }
        public string PersonName { get; set; } = string.Empty;
        public string IdNumberMasked { get; set; } = string.Empty;
        /// <summary>added | removed | fingerprint | face | card | access_off | access_on | email</summary>
        public string Action { get; set; } = string.Empty;
        /// <summary>Who did it: an e-mail, or "Customer" / "Staff" when unknown.</summary>
        public string By { get; set; } = string.Empty;
        public string? Detail { get; set; }
    }

    /// <summary>Body of POST api/bookings/{bookingDetailId}/attendants/by-cnic.</summary>
    public class VerifyBookingEmployeeRequest
    {
        public string? IdNumber { get; set; }
    }

    /// <summary>GET api/booking/my/{bookingId}/employees (data).</summary>
    public class BookingEmployeesDto
    {
        public int BookingId { get; set; }
        public string? Space { get; set; }
        public string? Location { get; set; }
        public int Seats { get; set; }
        public int Used { get; set; }
        public bool CanManage { get; set; }
        /// <summary>Why the employees can't be changed (null when they can).</summary>
        public string? Reason { get; set; }
        /// <summary>False when a fingerprint / face can't be added now (booking not confirmed / ended, access suspended, room has no machine).</summary>
        public bool CanEnroll { get; set; }
        /// <summary>Plain words why not (null when CanEnroll).</summary>
        public string? EnrollBlockedReason { get; set; }
        public List<BookingEmployeeDto> Employees { get; set; } = new();
        /// <summary>The booking's owner: takes one seat per booking (included in Used; on a several-room booking in the
        /// room with the lowest BookingDetailId), never listed in Employees.</summary>
        public BookingOwnerDto? Owner { get; set; }
        public List<SavedEmployeeDto> SavedEmployees { get; set; } = new();
        /// <summary>Several-room booking with 2+ active rooms: the room (BookingDetailId) this list is for; else left out.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? RoomId { get; set; }
        /// <summary>Several-room booking with 2+ active rooms: its active rooms in detail Id order (pick one with ?room=); else left out.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<BookingEmployeeRoomDto>? Rooms { get; set; }
    }

    /// <summary>One active room of a several-room booking (GET employees, rooms).</summary>
    public class BookingEmployeeRoomDto
    {
        public int BookingDetailId { get; set; }
        public string Name { get; set; } = string.Empty;
        public int Seats { get; set; }
        /// <summary>Seats used on this room, counted like <see cref="BookingEmployeesDto.Used"/>.</summary>
        public int Used { get; set; }
    }

    public class BookingEmployeeDto
    {
        public int PersonId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        /// <summary>True when there is no e-mail on record: the person can't use the app's door feature until the customer adds one.</summary>
        public bool NeedsEmail { get; set; }
        public string Phone { get; set; } = string.Empty;
        public string IdType { get; set; } = string.Empty;
        public string IdNumber { get; set; } = string.Empty;
        /// <summary>yyyy-MM-dd (Pakistan date).</summary>
        public string? AddedOn { get; set; }
        /// <summary>"pending" (waiting for the CNIC check at the branch) or "active" (on the booking).</summary>
        public string Status { get; set; } = "active";
        /// <summary>"customer" or "staff".</summary>
        public string AddedBy { get; set; } = "staff";
        public BookingEmployeeAccessDto Access { get; set; } = new();
    }

    public class BookingOwnerDto
    {
        /// <summary>Null until the owner has a person record (first fingerprint / face).</summary>
        public int? PersonId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string Cnic { get; set; } = string.Empty;
        /// <summary>The customer record's phone; the page shows it when the owner's access profile has none.</summary>
        public string Phone { get; set; } = string.Empty;
        public BookingEmployeeAccessDto Access { get; set; } = new();
    }

    /// <summary>A row of dbo.WN_BookingEmployees_GetOwner (ATT_05).</summary>
    public class BookingOwnerRow
    {
        public int BookingId { get; set; }
        public int CustomerId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string Cnic { get; set; } = string.Empty;
        public int? PersonId { get; set; }
        public string? MachineId { get; set; }
    }

    /// <summary>What WorkNest staff have enrolled on the machines so far (all false while pending).</summary>
    public class BookingEmployeeAccessDto
    {
        public bool Fingerprint { get; set; }
        public bool Face { get; set; }
        public bool Card { get; set; }
    }

    /// <summary>One of the customer's people who is not on this booking (POST mode "existing").</summary>
    public class SavedEmployeeDto
    {
        public int PersonId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string IdType { get; set; } = string.Empty;
        public string IdNumber { get; set; } = string.Empty;
    }

    /// <summary>HTTP status + message + data of a booking-employee call (the controller wraps it in ApiResponse).</summary>
    public class BookingEmployeeOutcome
    {
        public int StatusCode { get; set; } = 200;
        public string Message { get; set; } = string.Empty;
        public object? Data { get; set; }
        public bool IsSuccessful => StatusCode is >= 200 and < 300;
    }

    // ---- rows of the WN_BookingEmployees_* procedures ----

    /// <summary>The customer's booking (WN_BookingEmployees_Get result 1; only returned to its owner).</summary>
    public class BookingEmployeeBookingRow
    {
        public int BookingId { get; set; }
        public int BookingStatusId { get; set; }
        public DateTime? StartOn { get; set; }
        public DateTime? EndOn { get; set; }
        public int? BookingDetailId { get; set; }
        public DateTime? DetailEnd { get; set; }
        public string? SpaceName { get; set; }
        public string? LocationName { get; set; }
        public int? CustomerId { get; set; }
    }

    /// <summary>A Pending or Verified request of the booking, with the person (WN_BookingEmployees_Get result 2).</summary>
    public class BookingEmployeeRequestRow
    {
        public int RequestId { get; set; }
        public int PersonId { get; set; }
        public string Status { get; set; } = string.Empty;
        /// <summary>UTC.</summary>
        public DateTime AddedAt { get; set; }
        public int? BookingDetailId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string Phone { get; set; } = string.Empty;
        public string IdType { get; set; } = string.Empty;
        public string IdNumber { get; set; } = string.Empty;
    }

    /// <summary>A person found by ID (WN_BookingEmployees_FindPerson).</summary>
    public class BookingEmployeePersonMatch
    {
        public int PersonId { get; set; }
        public string Name { get; set; } = string.Empty;
        /// <summary>Already one of this customer's people (WN_CustomerAttendants).</summary>
        public bool LinkedToCustomer { get; set; }
    }

    /// <summary>The Pending request for a CNIC on a booked space (WN_BookingEmployees_FindPendingByIdNumber).</summary>
    public class BookingEmployeePendingMatch
    {
        public int RequestId { get; set; }
        public int BookingId { get; set; }
        public int PersonId { get; set; }
        public int? CustomerId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string Phone { get; set; } = string.Empty;
        public string IdType { get; set; } = string.Empty;
        public string IdNumber { get; set; } = string.Empty;
    }
}
