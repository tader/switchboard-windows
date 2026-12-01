using System.IO;
using Switchboard;

internal static class AppUpdateTransferChecks {
    internal static void Run(string appRoot) {
        var root = Path.Combine(appRoot, "UpdateDownloads");
        var abandoned = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString())).FullName;
        File.WriteAllText(Path.Combine(abandoned, "partial.nupkg"), "interrupted transfer");

        var outside = Directory.CreateDirectory(Path.Combine(appRoot, "outside")).FullName;
        var sentinel = Path.Combine(outside, "keep.txt");
        File.WriteAllText(sentinel, "keep");
        var link = Path.Combine(abandoned, "junction");
        RuntimeRetentionChecks.Junction(link, outside);

        var unrelated = Directory.CreateDirectory(Path.Combine(root, "unrelated")).FullName;
        using (var transfer = AppUpdateTransfer.Create(appRoot)) {
            var activePackage = Path.Combine(transfer.Path, "active.nupkg");
            File.WriteAllText(activePackage, "active transfer");
            AppUpdateTransfer.Reclaim(appRoot);
            Require(File.Exists(activePackage), "The sweep removed an active transfer.");
            Require(!Directory.Exists(abandoned), "The interrupted transfer survived launch cleanup.");
            Require(File.Exists(sentinel), "The sweep traversed a junction.");
            Require(Directory.Exists(unrelated), "The sweep removed an unrelated entry.");
        }
        Require(Directory.GetFileSystemEntries(root).SequenceEqual(new[] { unrelated }),
            "Completing the transfer left temporary files behind.");

        var rootLinkParent = Directory.CreateDirectory(Path.Combine(appRoot, "root-link")).FullName;
        var rootLink = Path.Combine(rootLinkParent, "UpdateDownloads");
        RuntimeRetentionChecks.Junction(rootLink, outside);
        var outsideTransfer = Directory.CreateDirectory(Path.Combine(outside, Guid.NewGuid().ToString())).FullName;
        AppUpdateTransfer.Reclaim(rootLinkParent);
        Require(Directory.Exists(outsideTransfer), "The sweep followed a staging root junction.");
        Directory.Delete(rootLink);
    }

    private static void Require(bool condition, string message) {
        if (!condition) throw new Exception(message);
    }
}
