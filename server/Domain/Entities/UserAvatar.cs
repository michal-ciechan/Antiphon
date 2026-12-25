namespace Antiphon.Server.Domain.Entities;

/// <summary>GitHub #290: the values of <see cref="User.AvatarSource"/>.</summary>
public static class AvatarSources
{
    public const string Auto = "auto";
    public const string Chosen = "chosen";
    public const string Admin = "admin";
    public const string Alias = "alias";
    public const string Upload = "upload";
}

/// <summary>GitHub #290: the values of <see cref="UserAvatarUpload.Status"/>.</summary>
public static class AvatarUploadStatuses
{
    public const string Pending = "Pending";
    public const string Approved = "Approved";
}

/// <summary>
/// GitHub #290: a person's uploaded avatar picture (one per person; a new upload replaces it): a square PNG the browser cropped.
/// Pending while <c>People:Avatars:UploadsNeedApproval</c> holds it for an operator; a rejected upload is deleted.
/// </summary>
public class UserAvatarUpload
{
    public Guid UserId { get; set; }
    public byte[] Content { get; set; } = [];
    public string ContentType { get; set; } = "image/png";
    public string Sha256 { get; set; } = string.Empty;
    public int Size { get; set; }
    public string Status { get; set; } = AvatarUploadStatuses.Pending;
    public string UploadedBy { get; set; } = string.Empty;
    public DateTime UploadedAt { get; set; }
    public string? ReviewedBy { get; set; }
    public DateTime? ReviewedAt { get; set; }
}

/// <summary>GitHub #290: an icon an operator kept out of the random assignment and the picker (a robot for bots, say).</summary>
public class AvatarIconReservation
{
    public string Key { get; set; } = string.Empty;
    public string? Note { get; set; }
    public string ReservedBy { get; set; } = string.Empty;
    public DateTime ReservedAt { get; set; }
}
