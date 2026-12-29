namespace MeepleBoard.Domain.Entities
{
    /// <summary>
    /// A catalogue import refused or failed for a known reason. <see cref="Code"/> is stable (the app translates it);
    /// the message never carries internal details.
    /// </summary>
    public sealed class CatalogImportException : Exception
    {
        public CatalogImportException(string code, int statusCode = 409) : base(code)
        {
            Code = code;
            StatusCode = statusCode;
        }

        public string Code { get; }
        public int StatusCode { get; }
    }
}
