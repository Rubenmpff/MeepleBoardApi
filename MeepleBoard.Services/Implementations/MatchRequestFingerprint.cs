using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeepleBoard.Services.Mapping.Dtos;

namespace MeepleBoard.Services.Implementations
{
    /// <summary>
    /// What a create request asks for, without its key: SHA-256 of its JSON, as 64 hex characters. Retries of one draft
    /// send the same request and give the same fingerprint; any changed field gives another.
    /// </summary>
    public static class MatchRequestFingerprint
    {
        public static string Of(CreateMatchDto dto)
        {
            var node = JsonSerializer.SerializeToNode(dto)!.AsObject();
            node.Remove(nameof(CreateMatchDto.ClientRequestId));
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(node.ToJsonString()));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }
    }

    /// <summary>The request key was already used by this person for a different match request.</summary>
    public class MatchRequestConflictException : InvalidOperationException
    {
        public MatchRequestConflictException(Guid matchId)
            : base("Esta partida já foi guardada com outros dados. Abre-a para a corrigir.") => MatchId = matchId;

        /// <summary>The match saved with the key, so the person can open it (they created it).</summary>
        public Guid MatchId { get; }
    }
}
