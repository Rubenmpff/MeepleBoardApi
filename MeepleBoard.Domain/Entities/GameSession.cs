using System.ComponentModel.DataAnnotations;

namespace MeepleBoard.Domain.Entities
{
    /// <summary>
    /// Ciclo de vida de uma sessão:
    ///
    ///   Criada → Upcoming → Active → Closed
    ///                  ↘ Cancelled (fica no histórico; SESS-CANCEL)
    ///
    ///   Encerramento automático (independente do prazo de resposta):
    ///   - Início: sempre a hora marcada (ScheduledStartDate). Aceitar um
    ///     convite não muda o início, mesmo que chegue depois dessa hora.
    ///   - Fecha na hora marcada + 24 h, salvo se o organizador escolher outra
    ///     hora de fim (ClosesAt) até à hora marcada + 48 h.
    ///   - Só fica Active com pelo menos um convidado aceite; sem nenhum até ao
    ///     prazo de resposta, o SessionCleanupJob cancela-a.
    ///   - O SessionAutoCloseJob persiste o fim (EndDate = AutoCloseAt).
    ///
    /// Regras:
    ///   - ResponseDeadline: data limite para os convidados responderem.
    ///     Se não for definida, usa-se ScheduledStartDate como limite.
    ///   - Se chegar ao ResponseDeadline com menos de 1 aceitação (além do organizer),
    ///     o SessionCleanupJob cancela e apaga a sessão.
    ///   - Organizer pode cancelar manualmente enquanto Upcoming.
    ///   - Sessões canceladas ficam no histórico como «Cancelada», com os convites, sem ações (SESS-CANCEL).
    ///   - Partida esquecida (SESS-ESQ01): os jogadores aceites registam-na até 48 h depois do fim, com a data
    ///     dentro do período da sessão.
    /// </summary>
    public class GameSession
    {
        [Key]
        public Guid Id { get; private set; }

        [Required, MaxLength(200)]
        public string Name { get; private set; } = string.Empty;

        [Required]
        public Guid OrganizerId { get; private set; }
        public virtual User Organizer { get; private set; } = null!;

        [MaxLength(200)]
        public string? Location { get; private set; }

        /// <summary>
        /// Data/hora planeada para começar (UTC).
        /// </summary>
        [Required]
        public DateTime ScheduledStartDate { get; private set; }

        /// <summary>
        /// Data limite para os convidados responderem ao convite.
        /// Se null, usa ScheduledStartDate como limite.
        /// O SessionCleanupJob cancela a sessão se chegar aqui
        /// com menos de 1 aceitação além do organizer.
        /// </summary>
        public DateTime? ResponseDeadline { get; private set; }

        /// <summary>
        /// Data de criação da sessão.
        /// </summary>
        public DateTime StartDate { get; private set; } = DateTime.UtcNow;

        /// <summary>
        /// Data de encerramento (Closed ou Cancelled).
        /// </summary>
        public DateTime? EndDate { get; private set; }

        /// <summary>
        /// True se a sessão foi cancelada (manualmente ou por falta de participantes).
        /// </summary>
        public bool IsCancelled { get; private set; } = false;

        /// <summary>
        /// Hora de fim escolhida pelo organizador (UTC). Null: hora marcada + 24 h.
        /// </summary>
        public DateTime? ClosesAt { get; private set; }

        /// <summary>
        /// True quando foi o encerramento automático a terminar a sessão.
        /// </summary>
        public bool ClosedAutomatically { get; private set; }

        /// <summary>
        /// Jogo previsto (opcional). Indica a intenção do organizador; não limita os jogos
        /// registados na sessão, e alterá-lo não muda partidas, prazo nem horas.
        /// </summary>
        public Guid? PlannedGameId { get; private set; }
        public virtual Game? PlannedGame { get; private set; }

        public static readonly TimeSpan DefaultDuration = TimeSpan.FromHours(24);
        public static readonly TimeSpan MaxDuration = TimeSpan.FromHours(48);

        public virtual ICollection<GameSessionPlayer> Players { get; private set; }
            = new HashSet<GameSessionPlayer>();

        public virtual ICollection<Match> Matches { get; private set; }
            = new HashSet<Match>();

        // ── Status calculado ───────────────────────────────────────────────────

        /// <summary>
        /// Status da sessão calculado com base no estado atual.
        ///   Cancelled → "Cancelled"
        ///   EndDate != null → "Closed"
        ///   UtcNow >= ScheduledStartDate E pelo menos 1 convidado aceite → "Active"
        ///   caso contrário → "Upcoming"
        ///
        ///   ⚠️ Uma sessão nunca fica "Active" sozinha (só com o organizer).
        ///   Se a hora chegar sem nenhum convidado ter aceite, mantém-se "Upcoming"
        ///   até o SessionCleanupJob a cancelar (ver ShouldAutoCancelNow).
        /// </summary>
        public string Status
        {
            get
            {
                if (IsCancelled) return "Cancelled";
                if (EndDate != null) return "Closed";
                if (DateTime.UtcNow >= ScheduledStartDate && AcceptedGuestCount >= 1)
                    // Past its end but not yet persisted by the job: already closed for everyone.
                    return DateTime.UtcNow >= AutoCloseAt ? "Closed" : "Active";
                return "Upcoming";
            }
        }

        /// <summary>
        /// A sessão está ativa quando chegou a hora marcada e ainda não foi encerrada/cancelada.
        /// </summary>
        public bool IsActive => Status == "Active";

        /// <summary>
        /// Data efectiva de deadline — ResponseDeadline se definida, senão ScheduledStartDate.
        /// </summary>
        public DateTime EffectiveDeadline => ResponseDeadline ?? ScheduledStartDate;

        /// <summary>
        /// Hora a que a sessão termina sozinha (UTC): a escolhida pelo organizador ou a hora marcada + 24 h.
        /// Conhecida desde a criação, para todos verem o início e o fim.
        /// </summary>
        public DateTime AutoCloseAt => ClosesAt ?? ScheduledStartDate + DefaultDuration;

        /// <summary>Limite para prolongar: 48 h depois da hora marcada.</summary>
        public DateTime LatestCloseAt => ScheduledStartDate + MaxDuration;

        /// <summary>
        /// Número de aceitações além do organizer.
        /// Usado pelo job para decidir se cancela automaticamente.
        /// </summary>
        public int AcceptedGuestCount => Players
            .Count(p => !p.IsOrganizer && p.Status == Domain.Enums.GameSessionInviteStatus.Accepted);

        // ── Construtores ───────────────────────────────────────────────────────

        // EF Core usa este construtor privado para materialização
        private GameSession() { }

        /// <summary>
        /// Cria uma nova sessão de jogo.
        /// </summary>
        /// <param name="name">Nome da sessão (obrigatório, mín. 3 chars).</param>
        /// <param name="organizerId">ID do organizador.</param>
        /// <param name="location">Local opcional.</param>
        /// <param name="scheduledStartDateUtc">Data/hora planeada (UTC).</param>
        /// <param name="responseDeadlineUtc">
        ///   Data limite para os convidados responderem (UTC).
        ///   Se null, usa ScheduledStartDate como limite.
        ///   Tem de ser anterior a ScheduledStartDate.
        /// </param>
        public GameSession(
            string name,
            Guid organizerId,
            string? location = null,
            DateTime? scheduledStartDateUtc = null,
            DateTime? responseDeadlineUtc = null)
        {
            if (organizerId == Guid.Empty)
                throw new ArgumentException("OrganizerId inválido.", nameof(organizerId));

            if (string.IsNullOrWhiteSpace(name) || name.Trim().Length < 3)
                throw new ArgumentException("O nome da sessão deve ter pelo menos 3 caracteres.", nameof(name));

            Id = Guid.NewGuid();
            Name = name.Trim();
            OrganizerId = organizerId;
            Location = location?.Trim();
            StartDate = DateTime.UtcNow;

            var sched = scheduledStartDateUtc?.ToUniversalTime() ?? StartDate;

            if (sched < StartDate.AddMinutes(-1))
                throw new ArgumentException("A data marcada não pode estar no passado.", nameof(scheduledStartDateUtc));

            ScheduledStartDate = sched;

            // ResponseDeadline: tem de ser antes de ScheduledStartDate
            if (responseDeadlineUtc.HasValue)
            {
                var deadline = responseDeadlineUtc.Value.ToUniversalTime();

                if (deadline < StartDate.AddMinutes(-1))
                    throw new ArgumentException("O prazo de resposta não pode estar no passado.", nameof(responseDeadlineUtc));

                if (deadline > ScheduledStartDate)
                    throw new ArgumentException("O prazo de resposta tem de ser antes da data da sessão.", nameof(responseDeadlineUtc));

                ResponseDeadline = deadline;
            }
        }

        // ── Métodos de negócio ─────────────────────────────────────────────────

        /// <summary>
        /// O organizador termina a sessão a decorrer (Closed), guardando a hora efetiva.
        /// Repetir não muda nada. Depois da hora de fim automática, guarda essa hora.
        /// Uma sessão agendada não se termina: cancela-se (CancelSession).
        /// Requer os jogadores carregados: o estado depende de quem aceitou.
        /// </summary>
        public void CloseSession()
        {
            if (IsCancelled)
                throw new InvalidOperationException("Sessão já foi cancelada.");

            if (EndDate != null)
                return; // já encerrada, idempotente

            // Past its automatic end: keep the time it actually ended.
            if (AutoClose(DateTime.UtcNow)) return;

            if (Status != "Active")
                throw new InvalidOperationException("Esta sessão ainda não começou. Para a desmarcar, usa Cancelar sessão.");

            EndDate = DateTime.UtcNow;
        }

        /// <summary>
        /// Encerramento automático: grava a hora prevista, não a hora em que o job correu.
        /// Repetir não altera nada.
        /// </summary>
        public bool AutoClose(DateTime nowUtc)
        {
            // Sem convidados aceites nunca chegou a decorrer: é o SessionCleanupJob que a cancela.
            if (IsCancelled || EndDate != null || AcceptedGuestCount < 1 || nowUtc < AutoCloseAt) return false;
            EndDate = AutoCloseAt;
            ClosedAutomatically = true;
            return true;
        }

        /// <summary>
        /// O organizador escolhe outra hora de fim enquanto a sessão decorre:
        /// mais tarde que agora e até 48 h depois da hora marcada.
        /// Terminar já usa CloseSession().
        /// </summary>
        public void SetClosesAt(DateTime closesAtUtc, DateTime nowUtc)
        {
            if (Status != "Active")
                throw new InvalidOperationException("Só é possível alterar o fim de uma sessão a decorrer.");
            var value = closesAtUtc.ToUniversalTime();
            if (value <= nowUtc.AddMinutes(1))
                throw new ArgumentException("Escolhe uma hora futura. Para terminar já, usa Terminar sessão.");
            if (value > LatestCloseAt.AddMinutes(1))
                throw new ArgumentException("A sessão pode durar no máximo 48 horas desde a hora marcada.");
            ClosesAt = value > LatestCloseAt ? LatestCloseAt : value;
        }

        /// <summary>
        /// Cancela a sessão (manualmente pelo organizer ou automaticamente pelo job).
        /// Fica no histórico (SESS-CANCEL).
        /// </summary>
        public void CancelSession()
        {
            if (EndDate != null && !IsCancelled)
                throw new InvalidOperationException("Sessão já foi encerrada e não pode ser cancelada.");

            if (IsCancelled)
                return; // idempotente

            if (Status == "Active")
                throw new InvalidOperationException("Não podes cancelar uma sessão que já está a decorrer. Usa CloseSession().");

            IsCancelled = true;
            EndDate = DateTime.UtcNow;
        }

        /// <summary>
        /// Reagenda a sessão (só quando Upcoming).
        /// </summary>
        public void Reschedule(DateTime newScheduledStartDateUtc, DateTime? newResponseDeadlineUtc = null)
        {
            if (IsCancelled)
                throw new InvalidOperationException("Sessão cancelada não pode ser reagendada.");

            if (EndDate != null)
                throw new InvalidOperationException("Sessão encerrada não pode ser reagendada.");

            if (DateTime.UtcNow >= ScheduledStartDate)
                throw new InvalidOperationException("Sessão já começou, não pode ser reagendada.");

            var utc = newScheduledStartDateUtc.ToUniversalTime();

            if (utc < DateTime.UtcNow.AddMinutes(-1))
                throw new ArgumentException("A nova data marcada não pode estar no passado.");

            ScheduledStartDate = utc;

            if (newResponseDeadlineUtc.HasValue)
            {
                var deadline = newResponseDeadlineUtc.Value.ToUniversalTime();
                if (deadline > ScheduledStartDate)
                    throw new ArgumentException("O prazo de resposta tem de ser antes da data da sessão.");
                ResponseDeadline = deadline;
            }
        }

        /// <summary>
        /// Define, altera ou remove (null) o jogo previsto enquanto a sessão está aberta.
        /// Só muda este campo: partidas, prazo de resposta e horas ficam como estão.
        /// </summary>
        public void SetPlannedGame(Guid? gameId)
        {
            if (Status is "Closed" or "Cancelled")
                throw new InvalidOperationException("Só podes alterar o jogo previsto de uma sessão aberta.");
            PlannedGameId = gameId == Guid.Empty ? null : gameId;
        }

        /// <summary>
        /// Atualiza o local da sessão.
        /// </summary>
        public void UpdateLocation(string? location)
        {
            Location = string.IsNullOrWhiteSpace(location) ? null : location.Trim();
        }

        /// <summary>
        /// Helper — só permite registar partidas quando Active.
        /// </summary>
        /// <summary>How long after its end a forgotten match can still be registered (SESS-ESQ01).</summary>
        public static readonly TimeSpan LateRegistrationWindow = TimeSpan.FromHours(48);

        /// <summary>Until when a forgotten match can be registered in this ended session; null when it cannot.</summary>
        public DateTime? LateRegistrationUntil => Status == "Closed" && EndDate is DateTime end ? end + LateRegistrationWindow : null;

        public bool CanRegisterMatches() => IsActive || (LateRegistrationUntil is DateTime until && DateTime.UtcNow < until);

        /// <summary>
        /// Verifica se a sessão deve ser cancelada automaticamente pelo job.
        /// Condições:
        ///   - Ainda não começou (Upcoming)
        ///   - Passou o EffectiveDeadline
        ///   - Menos de 1 aceitação além do organizer
        /// </summary>
        public bool ShouldAutoCancelNow()
        {
            return Status == "Upcoming"
                && DateTime.UtcNow >= EffectiveDeadline
                && AcceptedGuestCount < 1;
        }
    }
}