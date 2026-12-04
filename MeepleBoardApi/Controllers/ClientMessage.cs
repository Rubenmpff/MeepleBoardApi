using System.Reflection;
using Microsoft.AspNetCore.Mvc;

namespace MeepleBoardApi.Controllers
{
    /// <summary>
    /// The text of an exception that may be shown to the app.
    ///
    /// The services throw ArgumentException, InvalidOperationException, KeyNotFoundException and
    /// UnauthorizedAccessException with messages written for people («Não é possível convidar esta pessoa.»); the app
    /// shows them. Exceptions of the same types thrown inside .NET, EF Core or other libraries carry internal details
    /// (queries, types, paths): those are replaced by a generic text and logged, with the exception, for diagnosis.
    /// </summary>
    public static class ClientMessage
    {
        public const string Generic = "Não foi possível concluir o pedido.";

        private static readonly string[] OwnAssemblies = { "MeepleBoard.Services", "MeepleBoard.Domain", "MeepleBoard.Infra.Data", "MeepleBoardApi", "MeepleBoard.CrossCutting" };

        public static string Of(this ControllerBase controller, Exception exception)
        {
            if (IsOwn(exception)) return exception.Message;

            controller.HttpContext?.RequestServices.GetService<ILogger<ClientMessageLog>>()?.LogWarning(exception,
                "Internal {ExceptionType} answered with a generic message in {Method} {Path}",
                exception.GetType().Name, controller.Request?.Method, controller.Request?.Path.Value);
            return Generic;
        }

        // Thrown by MeepleBoard's own code (the method that threw lives in one of its assemblies).
        private static bool IsOwn(Exception exception)
        {
            var assembly = exception.TargetSite?.DeclaringType?.Assembly.GetName().Name;
            return assembly != null && Array.IndexOf(OwnAssemblies, assembly) >= 0;
        }

        public sealed class ClientMessageLog { }
    }
}
