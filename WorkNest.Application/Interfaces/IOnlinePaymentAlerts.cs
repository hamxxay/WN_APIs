namespace WorkNest.Application.Interfaces
{
    /// <summary>
    /// Staff e-mail alerts for payments that arrive on their own (EzPay / One Bill: internet banking, mobile banking, ATM, branch...).
    /// Enqueue never blocks and never throws: the alert is sent in the background, so the payment callback answers at once.
    /// </summary>
    public interface IOnlinePaymentAlerts
    {
        void Enqueue(OnlinePaymentAlert alert);
    }

    /// <summary>A payment that has been recorded on an invoice.</summary>
    public sealed record OnlinePaymentAlert(
        int InvoiceId,
        string? InvoiceNumber,
        string BillNo,
        decimal Amount,
        string? ReceivedVia,
        DateTime? ReceivedDate,
        TimeSpan? ReceivedTime,
        int NotificationId,
        string Source = "EzPay");
}
