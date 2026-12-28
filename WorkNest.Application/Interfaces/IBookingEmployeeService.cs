using System.Collections.Generic;
using System.Threading.Tasks;
using WorkNest.Application.DTOs.Attendant;

namespace WorkNest.Application.Interfaces
{
    /// <summary>
    /// Customer "Employees" on a booking. The owner (role general) adds people as Pending requests, which a sales
    /// executive verifies by CNIC at the branch; verified people are ordinary booking attendants (Attendants &amp;
    /// Access). Throws <see cref="BookingEmployeesNotInstalledException"/> until the EMP_01 database update is run.
    /// </summary>
    public interface IBookingEmployeeService
    {
        /// <summary>The signed-in user's WN_Users.Id (by email; older tokens carried the numeric id).</summary>
        Task<int?> ResolveUserIdAsync(string? email, string? idClaim);

        // room: a BookingDetailId of a several-room booking (?room=); null = the booking's own room, as before. A room that is
        // not an active room of this booking answers 400 "This room is not part of the booking.".
        Task<BookingEmployeeOutcome> GetAsync(int bookingId, int userId, int? room = null);
        Task<BookingEmployeeOutcome> AddAsync(int bookingId, int userId, AddBookingEmployeeRequest? body, int? room = null);
        Task<BookingEmployeeOutcome> RemoveAsync(int bookingId, int userId, int personId, int? room = null);

        /// <summary>The owner sets the e-mail of a person on the booking (the e-mail the app's door login must match). 404 not the owner's
        /// booking / person not on it; 400 invalid or used by another person.</summary>
        Task<BookingEmployeeOutcome> SetEmailAsync(int bookingId, int userId, int personId, SetBookingEmployeeEmailRequest? body, int? room = null);

        /// <summary>Staff (CMS): who was added / removed / enrolled / e-mail changed on the booking, newest first. The caller checks the staff's location scope.</summary>
        Task<List<BookingEmployeeHistoryItemDto>> GetHistoryAsync(int bookingId);

        /// <summary>
        /// The owner enrols a fingerprint or face (kind) for a person on the booking, on the room's machine + the Entrance
        /// machines (the staff / Access Officer enrolment). 400 when blocked (not confirmed, ended, access suspended, machine
        /// offline, nothing captured), 404 not the owner's booking, 409 while a capture runs for the room.
        /// </summary>
        Task<BookingEmployeeOutcome> EnrollAsync(int bookingId, int userId, int personId, string? kind, int? room = null);

        /// <summary>The owner enrols their own fingerprint / face (kind) on the room's machine; they are put on the room first.</summary>
        Task<BookingEmployeeOutcome> EnrollOwnerAsync(int bookingId, int userId, string? kind, int? room = null);

        /// <summary>Staff: the owner of the booking behind a booked space, with what is enrolled (null = none).</summary>
        Task<BookingOwnerDto?> GetOwnerForRoomAsync(int bookingDetailId);

        /// <summary>Staff: the owner as a person on the booked space (before their enrolment). Error is null when PersonId is set.</summary>
        Task<(int? PersonId, string? Error)> EnsureOwnerForRoomAsync(int bookingDetailId);

        /// <summary>
        /// Sales: verify a customer-added employee by CNIC and add them to the booked space. <paramref name="acceptOtherIds"/>
        /// (Access Officer): a passport / other ID number is accepted too (letters and digits), not only a 13-digit CNIC.
        /// </summary>
        Task<BookingEmployeeOutcome> VerifyByCnicAsync(int bookingDetailId, string? idNumber, int? staffUserId, bool allowOverCapacity,
            bool acceptOtherIds = false);

        /// <summary>
        /// Staff added a person to a booked space directly: a Pending request of that person on the booking is
        /// marked Verified. Best effort (nothing happens before the EMP_01 update is run).
        /// </summary>
        Task MarkVerifiedIfRequestedAsync(int bookingDetailId, int personId, int? staffUserId);

        /// <summary>People a customer added who are still waiting for the CNIC check and are not active on any booking:
        /// hidden from a sales executive's "someone already on this company" list (empty before EMP_01).</summary>
        Task<HashSet<int>> GetPendingOnlyPersonIdsAsync(int customerId);

        /// <summary>True when the customer added this person to this booking and the CNIC check has not been done yet.</summary>
        Task<bool> HasPendingRequestAsync(int bookingDetailId, int personId);
    }
}
