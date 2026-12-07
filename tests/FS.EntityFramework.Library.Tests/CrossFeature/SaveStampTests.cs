using FS.EntityFramework.Library.Interceptors;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace FS.EntityFramework.Library.Tests.CrossFeature;

/// <summary>The per-save stamp: one clock read, and a nested save's stamp never replaces the outer one.</summary>
public sealed class SaveStampTests
{
    [Fact]
    public void A_nested_stamp_restores_the_outer_one()
    {
        using var db = new DbContext(new DbContextOptionsBuilder().UseSqlite("DataSource=:memory:").Options);
        var outer = new SaveStamp();
        var inner = new SaveStamp();

        using (SaveStamp.Enter(db, outer))
        {
            using (SaveStamp.Enter(db, inner))
                Assert.Same(inner, SaveStamp.Of(db));
            Assert.Same(outer, SaveStamp.Of(db));
        }

        Assert.Null(SaveStamp.Of(db));
        using (SaveStamp.Enter(null, outer)) { } // no context: nothing to stamp
    }

    [Fact]
    public void The_clock_is_read_once_per_stamp()
    {
        var reads = 0;
        var stamp = new SaveStamp();
        var first = stamp.Now(() => new DateTime(++reads, DateTimeKind.Utc));

        Assert.Equal(first, stamp.Now(() => new DateTime(++reads, DateTimeKind.Utc)));
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task The_handler_changes_step_ignores_an_event_without_context()
    {
        var step = new HandlerChangesStep(null, null, new SaveStamp());
        var result = InterceptionResult<int>.SuppressWithResult(7);

        Assert.Equal(7, (await step.SavingChangesAsync(new DbContextEventData(null!, (_, _) => "", null!), result, Ct)).Result);
    }
}
