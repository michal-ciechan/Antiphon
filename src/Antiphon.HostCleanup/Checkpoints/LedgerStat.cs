using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.Checkpoints;

// CARD-1241: file metadata read without opening the file. Linux reads statx (type, device, inode, size,
// mtime, ctime; link count is not part of it); other platforms read type, size and the last write time
// only, with no file identity and no change time. A failed read is Unknown, which matches nothing.
// The stamp is not a content version: a writer can put size and mtime back, and a store through a shared memory
// mapping can leave it equal. The tool-copy authority pairs it with the content it recorded.
public readonly record struct LedgerStat(string Kind, ulong Device, ulong Inode, long Size, long Modified, long Changed)
{

    public static LedgerStat Unknown => new("unknown", 0, 0, 0, 0, 0);


    public bool Matches(LedgerStat other) => Kind != "unknown" && this == other;

    // Nanoseconds since the Unix epoch, the unit of Modified and Changed.
    public static long Now() => Now(CheckpointCleanupDefaults.Context);
    public static long Now(CheckpointCleanupContext context) => (context.Time.GetUtcNow().UtcTicks - DateTime.UnixEpoch.Ticks) * 100;

    public static LedgerStat Of(string full) => Of(CheckpointCleanupDefaults.Context, full);
    public static LedgerStat Of(CheckpointCleanupContext context, string full) => From(context.Io.Stat(full));
    public static LedgerStat Portable(string full) => From(CheckpointCleanupDefaults.Context.Io.Stat(full, portable: true));
    private static LedgerStat From(CheckpointStat stat) => new(stat.Kind, stat.Device, stat.Inode, stat.Size, stat.Modified, stat.Changed);
}
