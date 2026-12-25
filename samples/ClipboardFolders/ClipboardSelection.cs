using SuirenSDK.RDP;

// Application code. Only pass stable streams opened for this selection, after verifying
// their identities and obtaining consent. No paths are opened and no directories enumerated.
internal static class ClipboardSelection
{
    internal static async Task OfferApprovedAsync(RdpSession session,
        IReadOnlyList<(string RelativePath, Stream? File)> selection, CancellationToken token = default,
        RdpClipboardPolicy? policy = null)
    {
        token.ThrowIfCancellationRequested();
        int count = selection.Count;
        if (count is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(selection));
        var entries = new RdpClipboardTreeUpload[count];
        // Pass the same policy as the session to reject oversized streams before buffering.
        // Keep the sample's own allocation bound even if it is given unvalidated options.
        policy ??= new();
        const long maxBuffered = 64L * 1024 * 1024;
        if (policy.MaximumSendFileBytes is < 1 or > uint.MaxValue ||
            policy.MaximumSendTotalFileBytes is < 1 or > uint.MaxValue ||
            policy.MaximumFileBytes is < 0 or > uint.MaxValue || policy.MaximumTreeBytes is < 0 or > uint.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(policy));
        long single = Math.Min(policy.MaximumFileBytes, policy.MaximumSendFileBytes);
        long remaining = Math.Min(policy.MaximumTreeBytes, Math.Min(maxBuffered, policy.MaximumSendTotalFileBytes));
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var (path, file) = selection[i];
            if (file == null)
            {
                entries[i] = RdpClipboardTreeUpload.Directory(path);
                continue;
            }
            if (!file.CanRead || !file.CanSeek || file.Position != 0)
                throw new ArgumentException("Expected a selected stream at position zero.");
            long length = file.Length;
            if (length < 0 || length > single || length > remaining) throw new ArgumentOutOfRangeException(nameof(selection));
            remaining -= length;
            var bytes = new byte[length];
            await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            if (file.Position != length || file.Length != length) throw new IOException("Source length changed.");
            entries[i] = RdpClipboardTreeUpload.File(path, bytes);
        }
        await session.OfferClipboardTreeAsync(entries, token).ConfigureAwait(false);
    }
}
