using MeepleBoard.Domain.Enums;
using MeepleBoard.Services.DTOs;

public class GameSessionDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;

    public Guid OrganizerId { get; set; }
    public string OrganizerUserName { get; set; } = string.Empty;

    /// <summary>Data/hora planeada para iniciar (UTC).</summary>
    public DateTime ScheduledStartDate { get; set; }

    /// <summary>
    /// Data limite para os convidados responderem (UTC).
    /// Se null, usa ScheduledStartDate como limite.
    /// </summary>
    public DateTime? ResponseDeadline { get; set; }

    /// <summary>Data/hora real de criação (UTC).</summary>
    public DateTime StartDate { get; set; }

    public DateTime? EndDate { get; set; }

    /// <summary>SESS-ESQ01: until when a forgotten match can be registered in this ended session (null otherwise).</summary>
    public DateTime? LateRegistrationUntil { get; set; }

    /// <summary>Hora a que a sessão termina sozinha (UTC): hora marcada + 24 h, ou a escolhida pelo organizador.</summary>
    public DateTime AutoCloseAt { get; set; }

    /// <summary>Limite para prolongar (UTC): 48 h depois da hora marcada.</summary>
    public DateTime LatestCloseAt { get; set; }

    /// <summary>True quando o organizador escolheu a hora de fim.</summary>
    public bool CloseTimeChosen { get; set; }

    /// <summary>True quando a sessão terminou pelo encerramento automático.</summary>
    public bool ClosedAutomatically { get; set; }

    public string? Location { get; set; }

    /// <summary>Jogo previsto (opcional); não limita os jogos registados.</summary>
    public Guid? PlannedGameId { get; set; }
    public string? PlannedGameName { get; set; }
    public string? PlannedGameImageUrl { get; set; }

    /// <summary>Upcoming | Active | Closed | Cancelled</summary>
    public string Status { get; set; } = "Upcoming";

    /// <summary>Compatibilidade (true apenas quando Status == Active).</summary>
    public bool IsActive => Status == "Active";

    /// <summary>True se a sessão foi cancelada.</summary>
    public bool IsCancelled => Status == "Cancelled";

    /// <summary>
    /// False when the reader's pending invitation can no longer be accepted (a block with whoever organises or with an
    /// accepted participant). The app then shows a neutral text instead of «Aceitar»; the session itself is unchanged.
    /// </summary>
    public bool InviteAvailable { get; set; } = true;

    /// <summary>Whoever is in the session (pending or accepted) or declined: statuses 0–2, the ones every app version knows.</summary>
    public List<GameSessionPlayerDto> Players { get; set; } = new();

    /// <summary>
    /// Whoever left (3) or was removed (4), kept apart so that an app that predates these statuses never meets them
    /// (SESS-COMPAT01): it simply no longer lists them, which is what they are: no longer in the session.
    /// </summary>
    public List<GameSessionPlayerDto> FormerPlayers { get; set; } = new();
    public List<MatchDto> Matches { get; set; } = new();

    public int PlayerCount => Players?.Count ?? 0;
    private int? _matchCount;
    /// <summary>Matches the reader played in this session (S-LIST02); the list counts them in SQL without loading them.</summary>
    public int MatchCount { get => _matchCount ?? Matches?.Count ?? 0; set => _matchCount = value; }

    /// <summary>
    /// Número de aceitações além do organizer.
    /// Usado no frontend para mostrar progresso de confirmações.
    /// </summary>
    public int AcceptedGuestCount => Players?
        .Count(p => !p.IsOrganizer && p.Status == GameSessionInviteStatus.Accepted) ?? 0;

    /// <summary>
    /// Data efectiva de deadline para mostrar no frontend.
    /// ResponseDeadline se definida, senão ScheduledStartDate.
    /// </summary>
    public DateTime EffectiveDeadline => ResponseDeadline ?? ScheduledStartDate;
}