using System.Data;
using System.Globalization;
using System.Net;
using System.Text;
using System.Threading.Channels;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;

namespace WorkNest.API.Services
{
    /// <summary>
    /// Tells staff when a customer pays online (EzPay / One Bill: internet banking, mobile banking, ATM, branch...).
    /// The EzPay callback enqueues the payment once it is recorded on the invoice; this service looks up the customer,
    /// location and balance and sends:
    ///   - an e-mail to every address in PaymentAlerts:Emails (type "online_payment", mailbox chosen on Email Senders), and
    ///   - a WhatsApp message to every number in PaymentAlerts:WhatsAppNumbers (optional).
    /// Lists may be a JSON array or a comma-separated string. "PaymentAlerts:Enabled": false turns it off.
    /// Alerts are kept in memory only: a failed send is logged, never retried, and never affects the payment itself.
    /// </summary>
    public sealed class OnlinePaymentAlertService : BackgroundService, IOnlinePaymentAlerts
    {
        private static readonly CultureInfo Money = CultureInfo.GetCultureInfo("en-US");

        private readonly Channel<OnlinePaymentAlert> _queue = Channel.CreateBounded<OnlinePaymentAlert>(
            new BoundedChannelOptions(1000) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        private readonly IServiceScopeFactory _scopes;
        private readonly IConfiguration _config;
        private readonly ILogger<OnlinePaymentAlertService> _logger;

        public OnlinePaymentAlertService(IServiceScopeFactory scopes, IConfiguration config, ILogger<OnlinePaymentAlertService> logger)
        {
            _scopes = scopes;
            _config = config;
            _logger = logger;
        }

        private bool Enabled => _config.GetValue("PaymentAlerts:Enabled", true);

        public void Enqueue(OnlinePaymentAlert alert)
        {
            if (!Enabled) return;
            if (!_queue.Writer.TryWrite(alert))
                _logger.LogWarning("Payment alert for invoice {InvoiceId} ({Amount}) dropped: the alert queue is full.", alert.InvoiceId, alert.Amount);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("WorkNest Online Payment Alert Service started ({State}).", Enabled ? "on" : "off: PaymentAlerts:Enabled = false");
            try
            {
                await foreach (var alert in _queue.Reader.ReadAllAsync(stoppingToken))
                {
                    try { await SendAsync(alert, stoppingToken); }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                    catch (Exception ex) { _logger.LogError(ex, "Payment alert for invoice {InvoiceId} could not be sent.", alert.InvoiceId); }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        }

        private async Task SendAsync(OnlinePaymentAlert alert, CancellationToken ct)
        {
            var emails = List("PaymentAlerts:Emails");
            var phones = List("PaymentAlerts:WhatsAppNumbers");
            if (emails.Count == 0 && phones.Count == 0)
            {
                _logger.LogWarning("Payment alert for invoice {InvoiceId} not sent: set PaymentAlerts:Emails and/or PaymentAlerts:WhatsAppNumbers.", alert.InvoiceId);
                return;
            }

            var info = await LoadAsync(alert.InvoiceId, ct);
            var currency = info?.Currency ?? "PKR";
            var amount = $"{currency} {alert.Amount.ToString("N0", Money)}";
            var via = string.IsNullOrWhiteSpace(alert.ReceivedVia) ? alert.Source : $"{alert.Source} ({alert.ReceivedVia.Trim()})";
            var who = info?.Customer ?? "a customer";
            var invoiceNo = info?.InvoiceNumber ?? alert.InvoiceNumber ?? $"#{alert.InvoiceId}";
            var when = alert.ReceivedDate is { } d
                ? d.ToString("dd MMM yyyy", Money) + (alert.ReceivedTime is { } t ? " " + DateTime.Today.Add(t).ToString("hh:mm tt", Money) : "")
                : null;
            string? balance = info is null ? null
                : info.Outstanding <= 0 ? "Fully paid"
                : $"{currency} {info.Outstanding.ToString("N0", Money)} still due";

            using var scope = _scopes.CreateScope();

            if (emails.Count > 0)
            {
                var subject = $"Payment received: {amount} from {who} via {via}";
                var html = Html(amount, via, who, invoiceNo, alert.BillNo, info?.Location, info?.Space, when, balance, alert.NotificationId);
                var email = scope.ServiceProvider.GetRequiredService<IEmailService>();
                foreach (var to in emails)
                {
                    try
                    {
                        await email.SendTypedEmailAsync(EmailTypes.OnlinePayment, to, subject, html, "WorkNest Payments");
                    }
                    catch (EmailHeldException)
                    {
                        _logger.LogInformation("Payment alert e-mail to {To} held in Pending emails (Email Sending is off).", to);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Payment alert e-mail to {To} failed (invoice {InvoiceId}).", to, alert.InvoiceId);
                    }
                }
            }

            if (phones.Count > 0)
            {
                var text = new StringBuilder()
                    .AppendLine("WorkNest: payment received")
                    .AppendLine()
                    .AppendLine($"Amount: {amount}")
                    .AppendLine($"Customer: {who}")
                    .AppendLine($"Invoice: {invoiceNo}")
                    .AppendLine($"Paid via: {via}");
                if (!string.IsNullOrWhiteSpace(info?.Location)) text.AppendLine($"Location: {info!.Location}");
                if (when != null) text.AppendLine($"Received: {when}");
                if (balance != null) text.AppendLine($"Balance: {balance}");

                var whatsapp = scope.ServiceProvider.GetRequiredService<IWhatsAppInboxService>();
                foreach (var phone in phones)
                {
                    try
                    {
                        var (ok, _, error) = await whatsapp.SendToPhoneAsync(phone, "WorkNest Staff", text.ToString().TrimEnd(), null);
                        if (!ok) _logger.LogWarning("Payment alert WhatsApp to {Phone} not sent: {Error}", phone, error);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Payment alert WhatsApp to {Phone} failed (invoice {InvoiceId}).", phone, alert.InvoiceId);
                    }
                }
            }

            _logger.LogInformation("Payment alert sent for invoice {InvoiceNo}: {Amount} via {Via} ({Emails} e-mail(s), {Phones} WhatsApp).",
                invoiceNo, amount, via, emails.Count, phones.Count);
        }

        // ---- invoice details -------------------------------------------------------------------------------------

        private sealed record InvoiceInfo(string? InvoiceNumber, string? Customer, string? Location, string? Space, string Currency, decimal Outstanding);

        /// <summary>Customer, location and balance of the paid invoice; null when it cannot be read (the alert still goes out).</summary>
        private async Task<InvoiceInfo?> LoadAsync(int invoiceId, CancellationToken ct)
        {
            const string sql = @"
                SELECT TOP 1 i.InvoiceNumber,
                       ISNULL(i.CurrencyCode, 'PKR') AS CurrencyCode,
                       ISNULL(i.GrandTotal, 0) - ISNULL(i.WHTAmount, 0) - ISNULL(i.PaidTotal, 0) AS Outstanding,
                       l.Name AS LocationName,
                       COALESCE(NULLIF(s.Name, ''), s.Code) AS SpaceName,
                       COALESCE(cust.Name, NULLIF(u.Name, ''), NULLIF(u.Email, '')) AS CustomerName
                  FROM dbo.WN_Invoices i WITH (NOLOCK)
                  LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
                  LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
                  LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = COALESCE(i.LocationId, s.LocationId)
                  LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = ISNULL(b.UserId, i.UserId)
                 OUTER APPLY (SELECT TOP 1 COALESCE(NULLIF(cu.Company, ''), NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, ' ', cu.LastName))), ''), cu.Email) AS Name
                                FROM dbo.WN_Customers cu WITH (NOLOCK)
                               WHERE (b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode)
                                  OR (ISNULL(b.UserId, i.UserId) IS NOT NULL AND cu.UserId = ISNULL(b.UserId, i.UserId))
                                  OR (u.Email IS NOT NULL AND cu.Email = u.Email)) cust
                 WHERE i.Id = @Id;";
            try
            {
                await using var conn = new SqlConnection(_config.GetConnectionString("DefaultConnection"));
                await conn.OpenAsync(ct);
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.Add("@Id", SqlDbType.Int).Value = invoiceId;
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) return null;
                string? Str(string name) => r[name] is DBNull ? null : Convert.ToString(r[name], CultureInfo.InvariantCulture)?.Trim();
                return new InvoiceInfo(
                    Str("InvoiceNumber"),
                    Str("CustomerName"),
                    Str("LocationName"),
                    Str("SpaceName"),
                    Str("CurrencyCode") ?? "PKR",
                    r["Outstanding"] is DBNull ? 0m : Convert.ToDecimal(r["Outstanding"], CultureInfo.InvariantCulture));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Payment alert: details of invoice {InvoiceId} could not be read; sending without them.", invoiceId);
                return null;
            }
        }

        // ---- helpers ---------------------------------------------------------------------------------------------

        /// <summary>A setting given as a JSON array or as one comma / semicolon separated string.</summary>
        private List<string> List(string key)
        {
            var section = _config.GetSection(key);
            var values = section.GetChildren().Any()
                ? section.GetChildren().Select(c => c.Value)
                : (section.Value ?? "").Split(new[] { ',', ';' });
            return values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static string Html(string amount, string via, string customer, string invoiceNo, string billNo,
            string? location, string? space, string? when, string? balance, int notificationId)
        {
            static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
            var rows = new List<(string, string?)>
            {
                ("Customer", customer),
                ("Invoice", invoiceNo),
                ("One Bill number", billNo),
                ("Paid via", via),
                ("Location", location),
                ("Space", space),
                ("Received", when),
                ("Balance", balance),
                ("EzPay notification", notificationId > 0 ? $"#{notificationId}" : null),
            };
            var sb = new StringBuilder();
            sb.Append("<div style=\"font-family:Segoe UI,Arial,sans-serif;color:#1f2933;max-width:560px\">");
            sb.Append("<p style=\"margin:0 0 4px;font-size:14px;color:#52606d\">Payment received</p>");
            sb.Append($"<p style=\"margin:0 0 16px;font-size:26px;font-weight:600\">{E(amount)}</p>");
            sb.Append("<table cellpadding=\"6\" cellspacing=\"0\" style=\"border-collapse:collapse;font-size:14px;width:100%\">");
            foreach (var (label, value) in rows)
            {
                if (string.IsNullOrWhiteSpace(value)) continue;
                sb.Append($"<tr><td style=\"color:#52606d;border-bottom:1px solid #e4e7eb;width:40%\">{E(label)}</td>");
                sb.Append($"<td style=\"border-bottom:1px solid #e4e7eb\">{E(value)}</td></tr>");
            }
            sb.Append("</table>");
            sb.Append("<p style=\"margin:16px 0 0;font-size:12px;color:#7b8794\">The payment has already been recorded on the invoice. This is an automatic message from WorkNest.</p>");
            sb.Append("</div>");
            return sb.ToString();
        }
    }
}
