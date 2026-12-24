using System.Diagnostics;
using static ClipboardAssertions;
using SuirenSDK.RDP;

internal static class ClipboardStorageTests
{
    private static RdpClipboardTreeList Tree(params RdpClipboardTreeEntry[] entries) => new(true, entries);
    private static RdpClipboardTreeEntry Folder(string path) => new(path, null);
    private static readonly RdpClipboardFile Payload = new("same.txt", 3);
    private static readonly RdpClipboardTreeList Offer = Tree(
        Folder("日本語"), Folder(@"日本語\empty"), Folder("second"), new(@"日本語\same.txt", Payload),
        new(@"second\same.txt", new("same.txt", 0)), new("zero", new("zero", 0)));

    internal static async Task RunAsync()
    {
        // Even synthesized metadata must fail before the first native call.
        static void Reject(string name, RdpClipboardTreeList tree, string reason)
        {
            try { ClipboardStorage.ValidateOffer(name, tree); }
            catch (InvalidDataException) { Require(true, "Storage." + reason); return; }
            throw new Exception("Accepted unsafe output.");
        }

        foreach (var bad in new[] { "", ".", "..", "a.", "a ", "  ", "a:b", "\0", "a/b", "NUL.txt",
            @"\leaf", @"..\leaf", @"\\server\share", @"C:\x", @"\\?\C:\x", "com¹.dat", "LPT9 .txt",
            "conout$", "prn", "aux", "bad\u202efile", "bad\u2066file", "\ud800", new string('a', 256) })
        {
            Reject(bad, Offer, "Wrapper.Invalid");
            Reject("safe", Tree(Folder(bad)), "Entry.Invalid");
        }
        Reject("safe", new(false, Offer.Entries), "Offer.Failed");
        Reject("safe", Tree(), "Offer.Empty");
        Reject("safe", Tree(Folder("a"), Folder(@"a\\leaf")), "Offer.Separator");
        Reject("safe", Tree(Folder("a"), Folder(@"a\..")), "Offer.Traversal");
        Reject("safe", Tree(Folder("a"), Folder(@"a\foo:bar")), "Offer.ADS");
        Reject("safe", Tree(Folder("a"), Folder(@"A\leaf")), "Offer.ParentCase");
        Reject("safe", Tree(Folder("a"), Folder("A")), "Offer.SiblingCase");
        Reject("safe", Tree(Folder("é"), Folder("e\u0301")), "Offer.NFC");
        Reject("safe", Tree(new RdpClipboardTreeEntry("other", Payload)), "Offer.LeafMismatch");
        Reject("safe", Tree(new("a", new("a", uint.MaxValue)), new("b", new("b", 1))), "Offer.Total");
        Reject("safe", Tree(Enumerable.Range(1, 17).Select(n => Folder(string.Join('\\', Enumerable.Repeat("a", n)))).ToArray()), "Offer.Depth");
        Reject("safe", Tree(Enumerable.Range(1, 129).Select(n => Folder($"f{n}")).ToArray()), "Offer.Count");
        Reject("safe", Tree(Folder(@"p\q")), "Offer.MissingParent");
        Reject("safe", Tree(Folder(@"p\q"), Folder("p")), "Offer.ChildFirst");
        Reject("safe", Tree(new("a", new("a", 0)), Folder(@"a\b")), "Offer.FileParent");
        Reject("safe", Tree(Folder("abcd"), Folder(@"abcd\" + new string('x', 255))), "Offer.PathLength");
        Require(ClipboardStorage.ValidateOffer("batch", Offer).SequenceEqual(Offer.Entries), "Storage.Offer.Valid");

        foreach (string invalid in new[] { "", ".", "x:", @"C:\", @"C:relative", @"\root", @"C:/dir",
            @"\\server\share", @"\\?\C:\dir", @"\\.\C:\dir", @"1:\abc", @"C:\\dir", @"C:\dir\\",
            @"C:\dir/leaf", @"C:\dir\..", @"C:\dir\.", @"C:\dir \leaf", @"C:\dir:N", @"C:\nul.txt",
            @"C:\dir\" + new string('a', 256), @"C:\" + string.Join('\\', Enumerable.Repeat("p", 129)),
            @"C:\" + new string('z', 32765) })
        {
            try { ClipboardStorage.Components(invalid); }
            catch (InvalidDataException) { Require(true, "Storage.Selection.Invalid"); continue; }
            throw new Exception("Accepted ambiguous selected directory.");
        }
        Require(ClipboardStorage.Components(@"C:\日本語\folder\").SequenceEqual(new[] { "日本語", "folder" }),
            "Storage.Selection.Valid");
        Require(ClipboardStorage.Components(@"c:\" + string.Join('\\', Enumerable.Repeat("p", 128))).Length == 128,
            "Storage.Selection.Depth");
        McsTests.Check(true, "Application rejects invalid names, aliases and hierarchies before opening storage");
        if (!OperatingSystem.IsWindows())
        {
            try { using var unsupported = ClipboardStorage.PinLocalRoot(@"C:\root"); }
            catch (PlatformNotSupportedException)
            {
                Require(true, "Storage.PlatformGuard");
                Report();
                Console.WriteLine("SKIP Windows NTFS clipboard storage tests");
                return;
            }
            throw new Exception("Expected the sample to require Windows.");
        }
        var temp = Directory.CreateTempSubdirectory("rdp-clipboard-");
        try { await WindowsAsync(temp.FullName); }
        finally { temp.Delete(recursive: true); }
        Report();
    }

    private static Task NeverReceive(RdpClipboardDownload _, CancellationToken __) =>
        throw new Exception("Content requested before safe creation.");

    private static async Task WindowsAsync(string temp)
    {
        var parent = Directory.CreateDirectory(Path.Combine(temp, "parent")).FullName;
        var root = Directory.CreateDirectory(Path.Combine(parent, "root")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(temp, "outside")).FullName;
        var sentinel = Path.Combine(Directory.CreateDirectory(Path.Combine(outside, "inner")).FullName, "keep");
        File.WriteAllText(sentinel, "untouched");
        var result = Path.Combine(root, "batch");
        string moved = Path.Combine(outside, "moved");
        void CannotMove(string directory, string category)
        {
            try { Directory.Move(directory, moved); }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) &&
                (ex.HResult & 0xffff) is 5 or 32)
            {
                Require(!Directory.Exists(moved), category);
                return;
            }
            throw new Exception("Moved a pinned directory.");
        }

        async Task CannotUse(ClipboardStorage.PinnedRoot lease, string category)
        {
            try { await lease.SaveApprovedAsync("refused", Offer, NeverReceive); }
            catch (ObjectDisposedException)
            {
                Require(!Directory.Exists(Path.Combine(root, "refused")), category);
                return;
            }
            throw new Exception("Reused a released approval.");
        }
        using var closed = ClipboardStorage.PinLocalRoot(root);
        closed.Dispose();
        await CannotUse(closed, "Windows.Root.Disposed");

        using var pinned = ClipboardStorage.PinLocalRoot(root);
        Require(pinned.CanonicalPath.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase), "Windows.Root.Volume");
        Require(pinned.CanonicalPath.EndsWith(root[2..], StringComparison.OrdinalIgnoreCase), "Windows.Root.Suffix");
        CannotMove(root, "Windows.Root.Selected");
        CannotMove(parent, "Windows.Root.Ancestor");
        await pinned.SaveApprovedAsync("batch", Offer, async (download, token) =>
        {
            pinned.Dispose();
            await CannotUse(pinned, "Windows.Root.Busy");
            CannotMove(root, "Windows.Root.InFlight");
            CannotMove(Path.Combine(result, "second"), "Windows.Root.Sibling");
            await download.AppendAsync(new(Payload, 0, true, new byte[] { 1 }), token);
            await download.AppendAsync(new(Payload, 1, true, new byte[] { 2, 3 }), token);
        });
        await CannotUse(pinned, "Windows.Root.Consumed");
        Require(Directory.Exists(Path.Combine(result, "日本語", "empty")), "Windows.Save.EmptyFolder");
        Require(File.ReadAllBytes(Path.Combine(result, "日本語", "same.txt")).SequenceEqual(new byte[] { 1, 2, 3 }),
            "Windows.Save.Payload");
        Require(new FileInfo(Path.Combine(result, "second", "same.txt")).Length == 0, "Windows.Save.SameLeaf");
        Require(new FileInfo(Path.Combine(result, "zero")).Length == 0, "Windows.Save.Zero");
        McsTests.Check(true, "Windows clipboard saves approved files, keeps empty folders and pins directory identities");

        const uint collision = 0xC0000035, notDirectory = 0xC0000103, reparse = 0xC000050B;
        async Task Collision(string name)
        {
            using var lease = ClipboardStorage.PinLocalRoot(root);
            try { await lease.SaveApprovedAsync(name, Offer, NeverReceive); }
            catch (ClipboardStorage.RelativeOpenException ex) when (ex.Status == collision ||
                (name == "prior" && ex.Status == notDirectory) ||
                (name is "junction" or "symlink" && ex.Status == reparse))
            {
                Require(true, "Windows.Collision." + name);
                return;
            }
            throw new Exception("Overwrote an existing destination.");
        }
        await Collision("batch");
        var prior = Path.Combine(root, "prior");
        File.WriteAllText(prior, "keep");
        await Collision("prior");
        Require(File.ReadAllText(prior) == "keep", "Windows.Collision.PreservedFile");
        Require(File.Exists(Path.Combine(result, "zero")), "Windows.Collision.PreservedFolder");
        McsTests.Check(true, "Windows clipboard preserves existing files and directories");

        foreach (var reason in new[] { "cancelled", "disconnected", "truncated" })
        {
            using var stop = new CancellationTokenSource();
            using var lease = ClipboardStorage.PinLocalRoot(root);
            bool partial = false;
            try
            {
                await lease.SaveApprovedAsync(reason, Offer, async (download, token) =>
                {
                    await download.AppendAsync(new(Payload, 0, true, new byte[] { 1 }), token);
                    partial = true;
                    if (reason == "cancelled") stop.Cancel();
                    if (reason == "disconnected") throw new EndOfStreamException("Disconnected.");
                }, stop.Token);
                throw new Exception("Committed a partial transfer.");
            }
            catch (OperationCanceledException) when (reason == "cancelled" && stop.IsCancellationRequested) { }
            catch (EndOfStreamException ex) when (reason == "disconnected" && ex.Message == "Disconnected.") { }
            catch (EndOfStreamException ex) when (reason == "truncated" && ex.Message == "Incomplete file.") { }
            Require(partial, "Windows.Partial." + reason);
            Require(!Directory.Exists(Path.Combine(root, reason)), "Windows.Rollback." + reason);
            McsTests.Check(true, $"Windows clipboard rolls back {reason} output");
        }

        // Only an access/sharing denial at the competing open can skip the insertion branch.
        string raced = Path.Combine(root, "raced"), foreign = Path.Combine(raced, "late");
        bool inserted = false, denied = false;
        try
        {
            using var lease = ClipboardStorage.PinLocalRoot(root);
            var list = Tree(new("same.txt", Payload), new("late", new("late", 0)));
            await lease.SaveApprovedAsync("raced", list, async (download, token) =>
            {
                await download.AppendAsync(new(Payload, 0, true, new byte[] { 4, 5, 6 }), token);
                FileStream other;
                try { other = new FileStream(foreign, FileMode.CreateNew, FileAccess.Write); }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) &&
                    (ex.HResult & 0xffff) is 5 or 32)
                {
                    denied = true;
                    throw new OperationCanceledException("Competing writer denied.", ex);
                }
                using (other) other.WriteByte(42);
                inserted = true;
            });
            throw new Exception("Accepted a late collision.");
        }
        catch (AggregateException ex) when (inserted && ex.InnerExceptions.Count == 2 &&
            ex.InnerExceptions[0] is ClipboardStorage.RelativeOpenException { Status: collision } &&
            ex.InnerExceptions[1] is IOException)
        {
            Require(File.ReadAllBytes(foreign).SequenceEqual(new byte[] { 42 }), "Windows.Race.Foreign");
            Require(!File.Exists(Path.Combine(raced, "same.txt")), "Windows.Race.Own");
        }
        catch (OperationCanceledException) when (denied)
        {
            Require(!Directory.Exists(raced), "Windows.Race.DeniedRollback");
            Console.WriteLine("SKIP Foreign entry preservation (competing create denied)");
        }
        McsTests.Check(true, inserted ? "Windows clipboard never follows or removes a late foreign entry" :
            "Windows clipboard rolls back after competing create was denied");

        async Task CheckLink(string name)
        {
            var path = Path.Combine(root, name);
            try
            {
                Require(File.ReadAllText(Path.Combine(path, "inner", "keep")) == "untouched", "Windows.Link." + name + ".Live");
                foreach (var directory in new[] { path, Path.Combine(path, "inner") })
                {
                    try
                    {
                        using var badRoot = ClipboardStorage.PinLocalRoot(directory);
                        throw new Exception("Followed a reparse point during root selection.");
                    }
                    catch (IOException ex) when (ex is ClipboardStorage.ReparsePointException or
                        ClipboardStorage.RelativeOpenException { Status: reparse })
                    {
                        Require(true, "Windows.Link." + name + (directory == path ? ".Leaf" : ".Ancestor"));
                    }
                }
                await Collision(name);
                Require((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0, "Windows.Link." + name + ".Retained");
                Require(File.ReadAllText(sentinel) == "untouched", "Windows.Link." + name + ".Sentinel");
                Require(!Directory.Exists(Path.Combine(outside, "日本語")), "Windows.Link." + name + ".Outside");
                McsTests.Check(true, $"Windows clipboard refuses {name} and preserves its target");
            }
            finally { Directory.Delete(path); }
        }

        // Constant command, no selected or peer strings passed to cmd.exe.
        using var mklink = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            @"/d /c mklink /j junction ..\..\outside") { WorkingDirectory = root, UseShellExecute = false,
                RedirectStandardOutput = true }) ?? throw new IOException("Cannot start junction test.");
        await mklink.WaitForExitAsync();
        if (mklink.ExitCode != 0) throw new IOException("Cannot create test junction.");
        await CheckLink("junction");
        try { Directory.CreateSymbolicLink(Path.Combine(root, "symlink"), outside); }
        catch (Exception ex) when (ex is UnauthorizedAccessException ||
            (ex is IOException && (ex.HResult & 0xffff) == 1314))
        {
            Console.WriteLine("SKIP Windows symbolic link creation requires additional privileges");
            return;
        }
        await CheckLink("symlink");
    }
}
