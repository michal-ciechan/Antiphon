// antiphon-scripts slim-migration-designers [--repo <dir>]: cuts the target model copy from the designer of every EF
// migration that does not need it (Antiphon.Nightly.MigrationDesignerSlimming, docs/database-migrations.md) on the real
// file system. The repository defaults to the checkout this executable was built in, else the current directory. Exit 0
// done (changed or not), 1 a missing copy or an irregular designer (nothing written), 2 usage. ASCII only.
using System;
using System.IO.Abstractions;
using System.Linq;
using Antiphon.Nightly;

namespace Antiphon.Scripts
{
    internal static class SlimMigrationDesignersCommand
    {
        internal const string Name = "slim-migration-designers";

        internal const string Usage = MigrationDesignerSlimming.Usage;

        internal static int Run(string[] args) =>
            MigrationDesignerSlimming.Run(args.Skip(1).ToArray(), SourceCheckout.Root() ?? Environment.CurrentDirectory,
                Environment.CurrentDirectory, new FileSystem(), Console.Out, Console.Error);
    }
}
