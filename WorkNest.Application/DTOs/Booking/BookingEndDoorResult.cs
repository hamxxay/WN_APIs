namespace WorkNest.Application.DTOs.Booking
{
    /// <summary>What ending a booking did to its people on the door machines.</summary>
    /// <param name="People">Distinct enrolled people of the booking.</param>
    /// <param name="Deleted">People removed from the machines and their vault / user rows (complete removal).</param>
    /// <param name="Blocked">People blocked on the booked room only (the customer has another active booking).</param>
    /// <param name="QueuedMachines">Machines that were unreachable; a delete-user op (or block op) was queued for them.</param>
    /// <param name="Errors">Failures other than the machine being offline.</param>
    public record BookingEndDoorResult(int People, int Deleted, int Blocked, IReadOnlyList<string> QueuedMachines, IReadOnlyList<string> Errors);
}
