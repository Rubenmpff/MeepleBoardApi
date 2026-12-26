using MeepleBoard.CrossCutting.Security;
using MeepleBoard.Services.Interfaces;
using Microsoft.Extensions.Caching.Memory;

namespace MeepleBoardApi
{
    /// <summary>
    /// C12/D8 on the server: a signed-in person with a current legal version still to accept gets 403
    /// «legal_acceptance_required» for everything except what is needed to read and accept it, keep or end the session
    /// and delete the account. The answer is cached for a short time per person and dropped on acceptance.
    /// </summary>
    public static class LegalAcceptanceGate
    {
        public const string Code = "legal_acceptance_required";
        public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);
        public static string CacheKey(Guid userId) => "legal-pending:" + userId;

        /// <summary>Routes that never wait for an acceptance (lower case, under /MeepleBoard).</summary>
        public static bool IsAllowed(string method, string path)
        {
            var p = path.ToLowerInvariant().TrimEnd('/');
            if (p.StartsWith("/meepleboard/legal") || p.StartsWith("/meepleboard/auth/")) return true; // documents, acceptance, sign-in, refresh, logout
            if (p == "/meepleboard/users/me") return method is "GET" or "DELETE";                    // who is signed in; account deletion
            return p == "/meepleboard/users/me/deletion-summary" || p == "/meepleboard/users/push-token";
        }

        public static IApplicationBuilder UseLegalAcceptanceGate(this IApplicationBuilder app) => app.Use(async (context, next) =>
        {
            if (context.User.Identity?.IsAuthenticated != true || IsAllowed(context.Request.Method, context.Request.Path.Value ?? "")) { await next(); return; }
            Guid userId;
            try { userId = context.User.GetUserId(); } catch { await next(); return; }
            var legal = context.RequestServices.GetRequiredService<ILegalService>();
            var cache = context.RequestServices.GetService<IMemoryCache>();
            var pending = cache == null ? (await legal.GetStatusAsync(userId)).Pending
                : await cache.GetOrCreateAsync(CacheKey(userId), async entry => { entry.AbsoluteExpirationRelativeToNow = CacheFor; return (await legal.GetStatusAsync(userId)).Pending; });
            if (pending)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { code = Code, message = "Antes de continuar, aceita a versão em vigor dos documentos legais." });
                return;
            }
            await next();
        });
    }
}
