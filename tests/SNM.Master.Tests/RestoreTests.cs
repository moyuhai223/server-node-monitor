using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SNM.Master.Data;
using SNM.Master.Services;

namespace SNM.Master.Tests;

public class RestoreTests
{
    [Fact]
    public void SpaceCheckReservesBothSafetyCopyAndRollbackWorkspace()
    {
        const long margin = 64L * 1024 * 1024;
        Assert.Throws<IOException>(() => OfflineRestore.RequireSpace(margin + 499, 300, 100));
        OfflineRestore.RequireSpace(margin + 500, 300, 100);
        Assert.Throws<OverflowException>(() => OfflineRestore.RequireSpace(long.MaxValue, 100, long.MaxValue));
    }

    [Fact]
    public void OlderCompleteMigrationPrefixIsCompatibleButNotCurrent()
    {
        var dir=Directory.CreateTempSubdirectory("restore-schema-");
        try
        {
            var file=Path.Combine(dir.FullName,"older.db");
            using (var db=new SnmDbContext(new DbContextOptionsBuilder<SnmDbContext>().UseSqlite(new SqliteConnectionStringBuilder {DataSource=file,Pooling=false}.ToString()).Options))
                db.GetService<IMigrator>().Migrate(db.Database.GetMigrations().First());
            var info=OfflineRestore.Inspect(file);
            Assert.True(info.NeedsMigration); Assert.NotEqual(info.CurrentSchema,info.Schema);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("testing")]
    [InlineData("preparing")]
    public void InterruptedTrialOrReplaceRecoversAllOriginalFilesBeforeOpeningDatabase(string phase)
    {
        var dir = Directory.CreateTempSubdirectory("restore-test-");
        try
        {
            var paths = new DataPaths(dir.FullName); var svc = new OfflineRestore(paths);
            var opts = new DbContextOptionsBuilder<SnmDbContext>().UseSqlite(new SqliteConnectionStringBuilder {DataSource=paths.DbPath,Pooling=false}.ToString());
            using (var db=new SnmDbContext(opts.Options)) db.Database.Migrate();
            string file = Path.Combine(dir.FullName,"snapshot.db"); File.Copy(paths.DbPath,file);
            var bytes = File.ReadAllBytes(paths.DbPath); var wal = new byte[]{1,2,3}; File.WriteAllBytes(paths.DbPath+"-wal",wal);
            using var lease=OfflineRestore.Acquire(paths); var id=svc.Apply(file);
            File.WriteAllText(Path.Combine(dir.FullName,".restore-pending.json"),JsonSerializer.Serialize(new {Id=id,Phase=phase}));
            File.WriteAllBytes(paths.DbPath,[9]); File.WriteAllBytes(paths.DbPath+"-shm",[7]);
            using var boot=svc.GuardBoot(); Assert.False(boot.Pending);Assert.False(svc.Pending);
            Assert.Equal(bytes,File.ReadAllBytes(paths.DbPath));Assert.Equal(wal,File.ReadAllBytes(paths.DbPath+"-wal"));
            Assert.False(File.Exists(paths.DbPath+"-shm"));Assert.True(File.Exists(Path.Combine(dir.FullName,".snm-restore-"+id,"rolled-back")));
        }
        finally { dir.Delete(true); }
    }
}
