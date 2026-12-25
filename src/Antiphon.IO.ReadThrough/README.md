# Antiphon.IO.ReadThrough

A read-through cache decorator for [System.IO.Abstractions](https://github.com/TestableIO/System.IO.Abstractions).
Whole-file text reads are kept in memory and served again while the file is unchanged. Many files can be read at
once ahead of use, or warmed in the background.

```csharp
var fs = ReadThroughFileSystem.Shared;          // one per process, over the real disk
var warm = fs.Warm(paths);                      // returns at once; reads in the background
var text = fs.File.ReadAllText(path);           // from memory when kept and unchanged
var texts = fs.ReadAll(paths);                  // 16 at a time, in the paths' order
```

## Behaviour

- **Served from memory:** `File.ReadAllText`, `ReadAllLines` and `ReadLines` (and their async forms), with no
  encoding or a UTF-8 one that replaces invalid bytes, which is what `File.ReadAllText(path)` uses.
  - Other encodings, `ReadAllBytes`, `OpenText` and streams read the disk.
- **Freshness:** every read checks the file's length and last write time first. A kept text is served only while
  both are unchanged, so a rewrite by anyone, through this instance or not, is read again.
- **Settle time:** a file written in the last `SettleTime` (3 s) is read but not kept. Same-length rewrites inside
  one tick of the file system's clock cannot hide behind an unchanged write time (git's "racy clean" rule).
- **One read per file at a time:** callers that ask for the same settled file at once share one read. A caller
  whose read started after the file changed reads it again itself.
- **Writes through this instance** (`File.Write*`, `Append*`, `Delete`, `Move`, `Copy`, `Replace`, `Create`,
  `Open` for writing, `SetLastWriteTime`) drop the path's kept text first.
- **Failures are not kept:** a read that fails throws as `File.ReadAllText` would, and the next read tries again.
- **Parallel reads:** `Prefetch`, `ReadAll`, `ForEach` and `Warm` read `Readers` (16) files at once on threads of
  their own, not thread-pool workers. `Warm` returns at once and skips files it cannot read.
- **Memory:** texts stay until `Forget(path)` or `Clear()`. `CachedFiles` and `CachedChars` report the size.
- **Not intercepted:** `Directory`, `Path`, info objects, streams, `DriveInfo` and `FileSystemWatcher` go straight
  to the inner file system. A change made through them is still seen by the freshness check.
- **Known limit:** a file replaced by a different file with the same length and the same last write time (for
  example moved over it outside this instance) is not noticed.
