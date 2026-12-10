namespace SNM.Master.Services;

internal static class RestoreCommand
{
    private const string Usage = "snm-master restore --file SNAPSHOT.db [--data-dir DIR] [--dry-run]\nsnm-master restore --rollback [--data-dir DIR]";
    public static int Run(string[] args, string defaultDir)
    {
        try
        {
            if (args.SequenceEqual(new[]{"--help"})) { Console.WriteLine(Usage); return 0; }
            string? file = null, dir = null; bool dry = false, undo = false;
            for (int i=0; i<args.Length; i++)
                switch (args[i])
                {
                    case "--dry-run" when !dry: dry = true; break;
                    case "--rollback" when !undo: undo = true; break;
                    case "--file" when file is null && i+1<args.Length: file = args[++i]; break;
                    case "--data-dir" when dir is null && i+1<args.Length: dir = args[++i]; break;
                    default: throw new ArgumentException(Usage);
                }
            if (undo ? file is not null || dry : file is null) throw new ArgumentException(Usage);
            var paths = new DataPaths(dir ?? defaultDir); var restore = new OfflineRestore(paths);
            if (dry) { var info = restore.Preflight(file!); Console.WriteLine($"quick_check=ok schema={info.Schema} current={info.CurrentSchema} bytes={info.Bytes} target={paths.DbPath}"); return 0; }
            using var lease = OfflineRestore.Acquire(paths);
            if (undo) restore.Rollback(); else Console.WriteLine("restore-id=" + restore.Apply(file!));
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine("restore: " + ex.Message); return 1; }
    }
}
