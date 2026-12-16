namespace WorkNest.API.Middleware
{
    /// <summary>
    /// Logs every incoming request and outgoing response using Serilog.
    /// </summary>
    public class RequestLoggingMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly ILogger<RequestLoggingMiddleware> _logger;

        public RequestLoggingMiddleware(RequestDelegate next, ILogger<RequestLoggingMiddleware> logger)
        {
            _next   = next;
            _logger = logger;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            // The path only, never the query string: it can carry a sign-in token (?token=, ?access_token=) or the One Bill
            // key (?api_key=), and anyone who can read the log files could use them.
            _logger.LogInformation("Incoming {Method} {Path}",
                context.Request.Method,
                context.Request.Path);

            await _next(context);

            _logger.LogInformation("Outgoing {StatusCode} for {Method} {Path}",
                context.Response.StatusCode,
                context.Request.Method,
                context.Request.Path);
        }
    }
}
