using System.ComponentModel.DataAnnotations;

namespace MeepleBoard.Services.DTOs
{
    public class RegisterDto
    {
        [Required(ErrorMessage = "O nome de utilizador é obrigatório.")]
        public string UserName { get; set; } = string.Empty;

        [Required(ErrorMessage = "O email é obrigatório.")]
        [EmailAddress(ErrorMessage = "Email inválido.")]
        public string Email { get; set; } = string.Empty;

        [Required(ErrorMessage = "A palavra-passe é obrigatória.")]
        public string Password { get; set; } = string.Empty;

        // 🔹 Novo campo para definir se o registro vem de um mobile app
        public bool IsMobile { get; set; } = false;

        /// <summary>C12/D8: the exact current versions accepted when creating the account (older clients send none:
        /// nothing is recorded and they are asked at their first entry).</summary>
        public List<Guid>? AcceptedLegalDocumentIds { get; set; }
    }
}