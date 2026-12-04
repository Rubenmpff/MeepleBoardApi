using Microsoft.AspNetCore.HttpOverrides;

namespace MeepleBoardApi
{
    /// <summary>
    /// The client address used by the rate limits and the login guard, and the request scheme.
    ///
    /// X-Forwarded-For is never read directly: anyone can send it.
    /// - By default (local and DeviceTests, no proxy in front) forwarded headers are ignored: the address is the
    ///   connection's own.
    /// - With <c>ReverseProxy:TrustForwardedHeaders = true</c> (QA and production, behind the App Service front end)
    ///   only the last hop is taken (ForwardLimit 1): the value the front end appends. Values a client injects stay to
    ///   the left and are ignored. X-Forwarded-Proto gives the https scheme of links built by the API.
    /// </summary>
    public static class ClientAddress
    {
        public const string TrustSetting = "ReverseProxy:TrustForwardedHeaders";

        public static IServiceCollection AddClientAddress(this IServiceCollection services, IConfiguration configuration)
        {
            services.Configure<ForwardedHeadersOptions>(options =>
            {
                if (!configuration.GetValue<bool>(TrustSetting))
                {
                    options.ForwardedHeaders = ForwardedHeaders.None;
                    return;
                }
                // The App Service front end's addresses are not fixed, so any immediate sender is accepted,
                // but only its single, last entry is used.
                options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                options.ForwardLimit = 1;
                options.KnownNetworks.Clear();
                options.KnownProxies.Clear();
            });
            return services;
        }
    }
}
