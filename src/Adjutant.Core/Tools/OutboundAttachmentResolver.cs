using Adjutant.Core.Models;
using Adjutant.Core.Services;
using ModelContextProtocol;

namespace Adjutant.Core.Tools;

/// <summary>
/// Checks and resolves the <c>attachments</c> argument shared by <c>send_email</c> and the
/// draft tools, so a stash id is consumed the same way everywhere. Callers validate shapes
/// first, then do every check that can refuse the call, and resolve last: a refused call
/// leaves single-use stash ids available for a retry.
/// </summary>
internal static class OutboundAttachmentResolver
{
    /// <summary>
    /// Total decoded attachment payload limit per message. Keeps the JSON tool call within agent
    /// limits and matches typical provider caps (~25 MB).
    /// </summary>
    public const long MaxTotalAttachmentBytes = 25L * 1024 * 1024;

    /// <summary>
    /// First pass: structural validation only. Does NOT touch the attachment store. Throws an
    /// <see cref="McpException"/> naming the first malformed item.
    /// </summary>
    public static void ValidateShapes(List<OutboundEmailAttachment>? attachments)
    {
        if (attachments is not { Count: > 0 })
            return;

        var error = DescribeShapeError(attachments);
        if (error != null)
            throw new McpException(error);
    }

    /// <summary>The first structural problem in <paramref name="attachments"/>, or null.</summary>
    public static string? DescribeShapeError(List<OutboundEmailAttachment> attachments)
    {
        long inlineEstimatedBytes = 0;
        for (var i = 0; i < attachments.Count; i++)
        {
            var att = attachments[i];
            var hasInline = !string.IsNullOrEmpty(att.Base64Content);
            var hasId = !string.IsNullOrEmpty(att.AttachmentId);

            if (hasInline && hasId)
                return $"attachments[{i}]: set either 'base64Content' or 'attachmentId', not both.";
            if (!hasInline && !hasId)
                return $"attachments[{i}]: set either 'base64Content' (inline bytes) or 'attachmentId' (from POST /attachments).";
            if (hasInline && string.IsNullOrWhiteSpace(att.Name))
                return $"attachments[{i}].name is required when using base64Content.";
            if (hasInline)
            {
                // Cheap size estimate from base64 length; overestimates by up to 2 bytes per
                // attachment, which is fine for the 25 MB cap.
                inlineEstimatedBytes += (long)(att.Base64Content!.Length / 4) * 3;
                if (inlineEstimatedBytes > MaxTotalAttachmentBytes)
                    return $"Total inline attachment size exceeds {MaxTotalAttachmentBytes:N0} bytes.";
            }
        }
        return null;
    }

    /// <summary>
    /// Second pass: resolves <see cref="OutboundEmailAttachment.AttachmentId"/> entries to inline
    /// bytes by consuming them from the store. Single-use: consumed ids are removed, so an error
    /// after this point requires the agent to re-upload. Returns null for a null or empty list.
    /// </summary>
    public static List<OutboundEmailAttachment>? Resolve(
        IAttachmentStore attachmentStore, List<OutboundEmailAttachment>? attachments)
    {
        if (attachments is null)
            return null;

        var result = new List<OutboundEmailAttachment>(attachments.Count);
        long totalBytes = 0;

        for (var i = 0; i < attachments.Count; i++)
        {
            var att = attachments[i];

            if (!string.IsNullOrEmpty(att.AttachmentId))
            {
                var stored = attachmentStore.TryConsume(att.AttachmentId);
                if (stored == null)
                {
                    throw new McpException(
                        $"attachments[{i}]: attachmentId '{att.AttachmentId}' is unknown or expired, or this credential cannot access it. Upload the file or fetch the attachment again.");
                }
                totalBytes += stored.Bytes.Length;
                if (totalBytes > MaxTotalAttachmentBytes)
                    throw new McpException($"Total attachment size exceeds {MaxTotalAttachmentBytes:N0} bytes.");

                result.Add(new OutboundEmailAttachment
                {
                    Name = string.IsNullOrWhiteSpace(att.Name) ? stored.Name : att.Name,
                    ContentType = att.ContentType ?? stored.ContentType,
                    Base64Content = Convert.ToBase64String(stored.Bytes),
                });
            }
            else
            {
                // Inline base64 — already validated by ValidateShapes.
                result.Add(att);
            }
        }

        return result;
    }
}
