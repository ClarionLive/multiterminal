using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace MultiTerminal.API
{
    /// <summary>
    /// Records when a request was first seen by this app's middleware (task cd0c3383), as a
    /// <see cref="Stopwatch.GetTimestamp"/> in <see cref="HttpContext.Items"/>.
    /// </summary>
    internal static class RequestReceivedStamp
    {
        private const string ItemKey = "mt.requestReceivedTimestamp";

        public static Task Stamp(HttpContext context, Func<Task> next)
        {
            context.Items[ItemKey] = Stopwatch.GetTimestamp();
            return next();
        }

        /// <summary>The stamp for this request, or null when the middleware did not run.</summary>
        public static long? Get(HttpContext context)
            => context != null && context.Items.TryGetValue(ItemKey, out var value) && value is long stamp ? stamp : null;
    }
}
