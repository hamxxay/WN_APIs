using System;

namespace WorkNest.Application.Services.CombinedInvoices
{
    /// <summary>
    /// The customer's "keep invoices separate" option was changed, but dbo.WN_Customers_Update cannot save it yet
    /// (script CMB_44_customer_option has not run). Nothing was saved.
    /// </summary>
    public sealed class CustomerOptionMissingException : Exception
    {
        public const string UserMessage =
            "\"Keep invoices separate\" cannot be saved yet: the database needs script CMB_44_customer_option. Nothing was changed.";

        public CustomerOptionMissingException() : base(UserMessage) { }
    }
}
