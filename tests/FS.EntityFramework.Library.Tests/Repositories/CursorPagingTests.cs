using FS.EntityFramework.Library.Interfaces;

namespace FS.EntityFramework.Library.Tests.Repositories;

public sealed class CursorPagingTests : IDisposable
{
    private readonly TestHarness _host = TestHost.Build();
    private readonly IRepository<Product, int> _products;

    public CursorPagingTests()
    {
        Seed.NumberedProducts(_host.Db, 10);
        _products = _host.UnitOfWork.GetRepository<Product, int>();
    }

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task First_page_without_cursor_is_ordered_by_the_cursor()
    {
        var page = await _products.GetCursorPagedAsync<int>(3, 0, 0, p => p.Id, cancellationToken: Ct);

        // default(int) cursors are not "no cursor" for a value type: 0 means "after id 0"
        Assert.Equal([1, 2, 3], page.Items.Select(p => p.Id));
        Assert.Equal(3, page.Size);
        Assert.Equal(3, page.Count);
        Assert.Equal(1, page.FirstCursor);
        Assert.Equal(3, page.LastCursor);
        Assert.True(page.HasNext);
    }

    [Fact]
    public async Task A_null_value_type_cursor_is_the_first_page_in_both_directions()
    {
        // Regression (H2): a value-type cursor had no "no cursor" value. afterCursor: 0 is "after 0", so the first page
        // reported HasPrevious, and a descending first page was WHERE Id < 0: empty
        var ascending = await _products.GetCursorPagedAsync<int>(3, null, null, p => p.Id, cancellationToken: Ct);
        var descending = await _products.GetCursorPagedAsync<int>(3, null, null, p => p.Id,
            orderBy: q => q.OrderByDescending(p => p.Id), cancellationToken: Ct);

        Assert.Equal(("1,2,3", true, false), (string.Join(",", ascending.Items.Select(p => p.Id)), ascending.HasNext, ascending.HasPrevious));
        Assert.Equal(("10,9,8", true, false), (string.Join(",", descending.Items.Select(p => p.Id)), descending.HasNext, descending.HasPrevious));
    }

    [Fact]
    public async Task Nullable_value_type_cursors_walk_every_page_forward_and_backward_in_both_orders()
    {
        foreach (var desc in new[] { false, true })
        {
            Func<IQueryable<Product>, IOrderedQueryable<Product>>? order = desc ? q => q.OrderByDescending(p => p.Id) : null;
            var expected = desc ? Enumerable.Range(1, 10).Reverse().ToList() : Enumerable.Range(1, 10).ToList();

            // Forward from the first page
            var forward = new List<int>();
            int? after = null;
            var hasNext = true;
            for (var guard = 0; guard < 10 && hasNext; guard++)
            {
                var page = await _products.GetCursorPagedAsync<int>(4, after, null, p => p.Id, orderBy: order, cancellationToken: Ct);
                Assert.Equal(after != null, page.HasPrevious);
                forward.AddRange(page.Items.Select(p => p.Id));
                hasNext = page.HasNext;
                after = page.LastCursor;
            }

            Assert.False(hasNext);
            Assert.Equal(expected, forward);

            // Backward from the last item
            var backward = new List<int>();
            int? before = expected[^1];
            backward.Add(expected[^1]);
            var hasPrevious = true;
            for (var guard = 0; guard < 10 && hasPrevious; guard++)
            {
                var page = await _products.GetCursorPagedAsync<int>(4, null, before, p => p.Id, orderBy: order, cancellationToken: Ct);
                Assert.True(page.HasNext);
                backward.InsertRange(0, page.Items.Select(p => p.Id));
                hasPrevious = page.HasPrevious;
                before = page.FirstCursor;
            }

            Assert.Equal(expected, backward);
        }
    }

    [Fact]
    public async Task Nullable_value_type_cursors_work_with_projection()
    {
        var first = await _products.GetCursorPagedAsync<string, int>(p => p.Name, 3, null, null, p => p.Id,
            orderBy: q => q.OrderByDescending(p => p.Id), cancellationToken: Ct);
        var next = await _products.GetCursorPagedAsync<string, int>(p => p.Name, 3, first.LastCursor, null, p => p.Id,
            orderBy: q => q.OrderByDescending(p => p.Id), cancellationToken: Ct);

        Assert.Equal(("P10,P09,P08", false), (string.Join(",", first.Items), first.HasPrevious));
        Assert.Equal(("P07,P06,P05", true), (string.Join(",", next.Items), next.HasPrevious));
    }

    [Fact]
    public async Task Forward_paging_with_a_nullable_cursor_walks_all_pages()
    {
        var seen = new List<int>();
        string? after = null;
        var pages = 0;
        var done = false;
        for (var guard = 0; guard < 10 && !done; guard++) // bounded: a regression that never ends paging fails, not hangs
        {
            var page = await _products.GetCursorPagedAsync<string>(4, after, null, p => p.Name, cancellationToken: Ct);
            pages++;
            seen.AddRange(page.Items.Select(p => p.Id));
            Assert.Equal(after != null, page.HasPrevious);
            done = !page.HasNext;
            after = page.LastCursor;
        }

        Assert.True(done, $"paging did not end after {pages} pages (last cursor {after})");

        Assert.Equal(3, pages);
        Assert.Equal(Enumerable.Range(1, 10), seen);
    }

    [Fact]
    public async Task After_cursor_returns_the_following_items()
    {
        var page = await _products.GetCursorPagedAsync<string>(3, "P06", null, p => p.Name, cancellationToken: Ct);

        Assert.Equal(["P07", "P08", "P09"], page.Items.Select(p => p.Name));
        Assert.True(page.HasPrevious);
        Assert.True(page.HasNext);
        Assert.Equal("P07", page.FirstCursor);
        Assert.Equal("P09", page.LastCursor);
    }

    [Fact]
    public async Task Before_cursor_returns_the_items_immediately_preceding_it()
    {
        // Backward pagination: from a page whose first item is P07, the previous page is P04..P06.
        var page = await _products.GetCursorPagedAsync<string>(3, null, "P07", p => p.Name, cancellationToken: Ct);

        Assert.Equal(["P04", "P05", "P06"], page.Items.Select(p => p.Name));
        Assert.Equal("P04", page.FirstCursor);
        Assert.Equal("P06", page.LastCursor);
        Assert.True(page.HasPrevious); // P01..P03 are still before
        Assert.True(page.HasNext);     // P07 is after
    }

    [Fact]
    public async Task Before_cursor_of_a_value_type_pages_backward()
    {
        // Regression: for int cursors afterCursor was never null, so a 0 after-cursor always won and backward paging
        // returned the FIRST page (1, 2, 3) instead of the items before the cursor
        var page = await _products.GetCursorPagedAsync<int>(3, 0, 7, p => p.Id, cancellationToken: Ct);

        Assert.Equal([4, 5, 6], page.Items.Select(p => p.Id));
        Assert.True(page.HasPrevious);
        Assert.True(page.HasNext);

        var projected = await _products.GetCursorPagedAsync<string, int>(p => p.Name, 2, 0, 3, p => p.Id, cancellationToken: Ct);
        Assert.Equal(["P01", "P02"], projected.Items);
        Assert.False(projected.HasPrevious);
        Assert.True(projected.HasNext);

        // A real after-cursor still wins over a before-cursor
        var forward = await _products.GetCursorPagedAsync<int>(2, 4, 9, p => p.Id, cancellationToken: Ct);
        Assert.Equal([5, 6], forward.Items.Select(p => p.Id));
    }

    [Fact]
    public async Task Before_cursor_on_the_first_page_has_no_previous()
    {
        var page = await _products.GetCursorPagedAsync<string>(3, null, "P03", p => p.Name, cancellationToken: Ct);

        Assert.Equal(["P01", "P02"], page.Items.Select(p => p.Name));
        Assert.False(page.HasPrevious);
        Assert.True(page.HasNext);
    }

    [Fact]
    public async Task Before_cursor_with_an_explicit_order_returns_the_preceding_items()
    {
        var page = await _products.GetCursorPagedAsync<string>(2, null, "P05", p => p.Name,
            orderBy: q => q.OrderBy(p => p.Name), cancellationToken: Ct);

        Assert.Equal(["P03", "P04"], page.Items.Select(p => p.Name));
        Assert.True(page.HasPrevious);
    }

    [Fact]
    public async Task A_descending_order_turns_after_and_before_around()
    {
        // Regression: the cursor comparison ignored the direction of orderBy. With a descending list P10..P01,
        // "after P05" is P04, P03 and "before P05" is P07, P06.
        Func<IQueryable<Product>, IOrderedQueryable<Product>> byNameDesc = q => q.OrderByDescending(p => p.Name);
        var after = await _products.GetCursorPagedAsync<string>(2, "P05", null, p => p.Name, orderBy: byNameDesc, cancellationToken: Ct);
        var before = await _products.GetCursorPagedAsync<string>(2, null, "P05", p => p.Name, orderBy: byNameDesc, cancellationToken: Ct);

        Assert.Equal(["P04", "P03"], after.Items.Select(p => p.Name));
        Assert.Equal((true, true), (after.HasPrevious, after.HasNext));
        Assert.Equal(["P07", "P06"], before.Items.Select(p => p.Name));
        Assert.Equal((true, true), (before.HasPrevious, before.HasNext));

        // Value cursor, with a ThenBy wrapped around the primary descending key
        Func<IQueryable<Product>, IOrderedQueryable<Product>> byIdDesc = q => q.OrderByDescending(p => p.Id).ThenBy(p => p.Name);
        var valueAfter = await _products.GetCursorPagedAsync<int>(3, 8, 0, p => p.Id, orderBy: byIdDesc, cancellationToken: Ct);
        var valueBefore = await _products.GetCursorPagedAsync<int>(3, 0, 3, p => p.Id, orderBy: byIdDesc, cancellationToken: Ct);
        var lastBefore = await _products.GetCursorPagedAsync<int>(3, 0, 9, p => p.Id, orderBy: byIdDesc, cancellationToken: Ct);
        Assert.Equal([7, 6, 5], valueAfter.Items.Select(p => p.Id));
        Assert.Equal([6, 5, 4], valueBefore.Items.Select(p => p.Id));
        Assert.Equal([10], lastBefore.Items.Select(p => p.Id));
        Assert.False(lastBefore.HasPrevious);

        // Projected overload follows the same rule; an ascending orderBy keeps the usual meaning
        var projected = await _products.GetCursorPagedAsync<string, int>(p => p.Name, 2, 5, 0, p => p.Id, orderBy: byIdDesc, cancellationToken: Ct);
        var ascending = await _products.GetCursorPagedAsync<int>(2, 5, 0, p => p.Id, orderBy: q => q.OrderBy(p => p.Id), cancellationToken: Ct);
        Assert.Equal(["P04", "P03"], projected.Items);
        Assert.Equal([6, 7], ascending.Items.Select(p => p.Id));
    }

    [Fact]
    public async Task Predicate_includes_tracking_and_custom_order_are_applied()
    {
        var page = await _products.GetCursorPagedAsync<string>(10, null, null, p => p.Name,
            predicate: p => p.IsActive,
            orderBy: q => q.OrderByDescending(p => p.Name),
            includes: [p => p.Category!],
            disableTracking: false,
            cancellationToken: Ct);

        Assert.Equal(["P10", "P08", "P06", "P04", "P02"], page.Items.Select(p => p.Name));
        Assert.False(page.HasNext);
        Assert.False(page.HasPrevious);
        Assert.Equal(5, _host.Db.ChangeTracker.Entries<Product>().Count());
    }

    [Fact]
    public async Task Empty_page_has_no_cursors()
    {
        var page = await _products.GetCursorPagedAsync<string>(3, "P10", null, p => p.Name, cancellationToken: Ct);

        Assert.Empty(page.Items);
        Assert.Null(page.FirstCursor);
        Assert.Null(page.LastCursor);
        Assert.False(page.HasNext);
    }

    [Fact]
    public async Task Projected_cursor_paging_returns_projected_items_with_cursors()
    {
        var first = await _products.GetCursorPagedAsync<string, int>(p => p.Name, 4, 0, 0, p => p.Id, cancellationToken: Ct);
        Assert.Equal(["P01", "P02", "P03", "P04"], first.Items);
        Assert.Equal(1, first.FirstCursor);
        Assert.Equal(4, first.LastCursor);
        Assert.True(first.HasNext);

        var next = await _products.GetCursorPagedAsync<string, int>(p => p.Name, 4, first.LastCursor, 0, p => p.Id,
            predicate: p => p.Stock > 0, cancellationToken: Ct);
        Assert.Equal(["P05", "P06", "P07", "P08"], next.Items);
        Assert.True(next.HasPrevious);

        var ordered = await _products.GetCursorPagedAsync<string, string>(p => p.Name, 20, null, null, p => p.Name,
            orderBy: q => q.OrderByDescending(p => p.Id), cancellationToken: Ct);
        Assert.Equal("P10", ordered.Items[0]);
        Assert.False(ordered.HasNext);

        var empty = await _products.GetCursorPagedAsync<string, string>(p => p.Name, 2, "zzz", null, p => p.Name, cancellationToken: Ct);
        Assert.Empty(empty.Items);
        Assert.Null(empty.LastCursor);
    }

    [Fact]
    public async Task Projected_before_cursor_returns_the_items_immediately_preceding_it()
    {
        var page = await _products.GetCursorPagedAsync<int, string>(p => p.Id, 2, null, "P09", p => p.Name, cancellationToken: Ct);

        Assert.Equal([7, 8], page.Items);
        Assert.Equal("P07", page.FirstCursor);
        Assert.Equal("P08", page.LastCursor);
        Assert.True(page.HasPrevious);
        Assert.True(page.HasNext);
    }
}
