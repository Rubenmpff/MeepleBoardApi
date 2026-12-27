using MeepleBoard.CrossCutting.Availability;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Text.Json;

namespace MeepleBoard.CrossCutting.Middlewares
{
    public class ExceptionMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly ILogger<ExceptionMiddleware> _logger;

        public ExceptionMiddleware(RequestDelegate next, ILogger<ExceptionMiddleware> logger)
        {
            _next = next;
            _logger = logger;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            try
            {
                await _next(context);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // O cliente fechou a ligação: não é um erro do servidor e já não há a quem responder.
            }
            catch (Exception ex) when (TransientDatabaseError.Is(ex) && !context.Response.HasStarted)
            {
                // O servidor funciona mas a base de dados está momentaneamente indisponível: «tenta daqui a pouco», não «erro interno».
                _logger.LogWarning("Base de dados temporariamente indisponível em {Method} {Path}", context.Request.Method, context.Request.Path);
                await ServerAvailabilityMiddleware.Write(context, 503, new
                {
                    success = false,
                    code = "server_unavailable",
                    message = "O serviço está temporariamente indisponível. Tenta novamente dentro de momentos."
                }, ServerAvailabilityMiddleware.UnavailableRetryAfterSeconds);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro interno em {Method} {Path}", context.Request.Method, context.Request.Path);
                // Depois de a resposta começar, já não se pode trocar por outra.
                if (context.Response.HasStarted) throw;
                await HandleExceptionAsync(context, ex);
            }
        }

        private static Task HandleExceptionAsync(HttpContext context, Exception exception)
        {
            context.Response.ContentType = "application/json";
            context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;

            var response = new { message = "Erro interno no servidor. Tente novamente mais tarde." };

            return context.Response.WriteAsync(JsonSerializer.Serialize(response));
        }
    }
}