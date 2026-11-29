using MongoDB.Bson.Serialization.Attributes;

namespace Shared.Data.Models;

/// <summary>
/// Who a share link admits. Stored as the string values below.
/// </summary>
public static class ActivationShareAudience
{
    /// <summary>Any signed-in user who has the link.</summary>
    public const string SignedIn = "signed-in";

    /// <summary>A signed-in user whose email domain is on the share's domain list.</summary>
    public const string EmailDomain = "email-domain";

    /// <summary>A TenantParticipant or higher in the tenant, or a user with an explicit grant on the agent.</summary>
    public const string ExistingAccess = "existing-access";

    public static readonly IReadOnlyList<string> All = [SignedIn, EmailDomain, ExistingAccess];

    public static bool IsValid(string? audience) => audience != null && All.Contains(audience);
}

/// <summary>
/// The share setting embedded on an activation document. Only the SHA-256 hash of the secret is
/// queried; the readable secret is kept encrypted so the owner can copy the link again.
/// </summary>
[BsonIgnoreExtraElements]
public class ActivationShare
{
    [BsonElement("audience")]
    public string Audience { get; set; } = ActivationShareAudience.SignedIn;

    [BsonElement("domains")]
    public List<string> Domains { get; set; } = new();

    [BsonElement("enabled")]
    public bool Enabled { get; set; }

    [BsonElement("secret_hash")]
    [BsonIgnoreIfNull]
    public string? SecretHash { get; set; }

    [BsonElement("secret_encrypted")]
    [BsonIgnoreIfNull]
    public string? EncryptedSecret { get; set; }

    [BsonElement("updated_at")]
    public DateTime UpdatedAt { get; set; }

    [BsonElement("updated_by")]
    public string? UpdatedBy { get; set; }
}
