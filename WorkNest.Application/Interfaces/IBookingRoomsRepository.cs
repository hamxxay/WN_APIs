using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WorkNest.Application.DTOs.Booking;

namespace WorkNest.Application.Interfaces
{
    /// <summary>Rooms of a multi-room booking (scripts MRQ_03 to MRQ_14). Every read answers "single room" (false, null or empty) while <see cref="IsSetUpAsync"/> is false.</summary>
    public interface IBookingRoomsRepository
    {
        /// <summary>True when the columns, table, function and every changed procedure are in place.</summary>
        Task<bool> IsSetUpAsync(CancellationToken ct = default);

        /// <summary>The booking's DiscountMode is set.</summary>
        Task<bool> IsMultiRoomAsync(int bookingId, CancellationToken ct = default);

        /// <summary>The detail's booking has a DiscountMode.</summary>
        Task<bool> IsMultiRoomDetailAsync(int bookingDetailId, CancellationToken ct = default);

        /// <summary>Null for a single-room booking. Rooms come in detail Id order.</summary>
        Task<BookingRoomsInfo?> GetRoomsAsync(int bookingId, CancellationToken ct = default);

        /// <summary>Only the multi-room bookings among <paramref name="bookingIds"/>, in one query.</summary>
        Task<IReadOnlyDictionary<int, BookingRoomsInfo>> GetRoomsOfBookingsAsync(IReadOnlyCollection<int> bookingIds, CancellationToken ct = default);

        /// <summary>True when the space is an extra (not first) room of a live booking overlapping [from, to), other than <paramref name="exceptBookingId"/>.</summary>
        Task<bool> IsHeldAsExtraRoomAsync(int spaceId, DateTime from, DateTime to, int? exceptBookingId, CancellationToken ct = default);
    }
}
