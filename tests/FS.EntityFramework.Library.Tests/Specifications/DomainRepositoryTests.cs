using FS.EntityFramework.Library.Domain;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Tests.Specifications;

public sealed class DomainRepositoryTests : IDisposable
{
    public static readonly Guid O1 = Guid.Parse("00000000-0000-7000-8000-000000000001");
    public static readonly Guid O2 = Guid.Parse("00000000-0000-7000-8000-000000000002");
    public static readonly Guid O3 = Guid.Parse("00000000-0000-7000-8000-000000000003");
    public static readonly Guid O4 = Guid.Parse("00000000-0000-7000-8000-000000000004");
    public static readonly Guid O5 = Guid.Parse("00000000-0000-7000-8000-000000000005");

    private readonly TestHarness _host = TestHost.Build(b => b.WithDomainDrivenDesign().WithRepository<Order, Guid>().Complete());
    private readonly IDomainRepository<Order, Guid> _orders;

    public DomainRepositoryTests()
    {
        SeedOrders(_host.Db);
        _orders = _host.Services.GetRequiredService<IDomainRepository<Order, Guid>>();
    }

    public void Dispose() => _host.Dispose();

    /// <summary>
    /// Tenant 1: A-1 (O1, live, 2 lines, 1 note, customer Ada), A-2 (O2, soft deleted), A-3 (O4, live, 1 line).
    /// Tenant 2: B-1 (O3, soft deleted), B-2 (O5, live). Lines reference the seeded products.
    /// </summary>
    internal static void SeedOrders(TestDbContext db)
    {
        Seed.Products(db);
        var ada = new Customer { Name = "Ada", Email = "ada@example.com", PasswordHash = "stored-secret-hash" };
        var o1 = new Order(O1) { Number = "A-1", Priority = 1, Customer = ada, ShippingAddress = new Address("Main St", "Izmir") };
        o1.Lines.Add(new OrderLine { ProductId = 1, Quantity = 2, Tags = [new LineTag { Label = "red" }, new LineTag { Label = "big" }] });
        o1.Lines.Add(new OrderLine { ProductId = 2, Quantity = 1 });
        o1.Notes.Add(new OrderNote { Text = "fragile" });
        var o4 = new Order(O4) { Number = "A-3", Priority = 3 };
        o4.Lines.Add(new OrderLine { ProductId = 1, Quantity = 5 });
        db.Orders.AddRange(
            o1,
            new Order(O2) { Number = "A-2", Priority = 2, IsDeleted = true },
            new Order(O3) { Number = "B-1", Priority = 3, Tenant = 2, IsDeleted = true },
            o4,
            new Order(O5) { Number = "B-2", Priority = 1, Tenant = 2 });
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    private static List<string> Numbers(IEnumerable<Order> orders) => orders.Select(o => o.Number).ToList();

    [Fact]
    public async Task StreamAsync_consumes_domain_specification_without_tracking()
    {
        var found = new List<string>();
        await foreach (var order in _orders.StreamAsync(new TestSpec<Order>(order => order.Tenant == 1).Asc(order => order.Number), Ct))
            found.Add(order.Number);

        Assert.Equal(["A-1", "A-3"], found);
        Assert.Empty(_host.Db.ChangeTracker.Entries<Order>());
    }

    [Fact]
    public async Task FindAsync_applies_the_specification_expression_additional_criteria_and_ordering()
    {
        var spec = new TestSpec<Order>(o => o.Priority >= 1).Where(o => o.Number.StartsWith("A")).Desc(o => o.Priority);

        Assert.Equal(["A-3", "A-1"], Numbers(await _orders.FindAsync(spec, Ct)));
        Assert.Equal(["A-1"], Numbers(await _orders.FindAsync(new TestSpec<Order>(o => o.Priority == 1), Ct)));
    }

    [Fact]
    public async Task Multiple_order_expressions_are_combined_with_ThenBy()
    {
        var spec = new TestSpec<Order>().IgnoreAllFilters().Asc(o => o.Priority).Desc(o => o.Number);
        var descending = new TestSpec<Order>().IgnoreAllFilters().Desc(o => o.Priority).Asc(o => o.Number);

        Assert.Equal(["B-2", "A-1", "A-2", "B-1", "A-3"], Numbers(await _orders.FindAsync(spec, Ct)));
        Assert.Equal(["A-3", "B-1", "A-2", "A-1", "B-2"], Numbers(await _orders.FindAsync(descending, Ct)));
        Assert.Equal(5, Numbers(await _orders.FindAsync(spec.ClearOrder(), Ct)).Count);
    }

    [Fact]
    public async Task Query_filter_modes_default_soft_delete_only_and_all()
    {
        var byDefault = new TestSpec<Order>().Asc(o => o.Number);
        var withDeleted = new TestSpec<Order>().IgnoreSoftDelete().Asc(o => o.Number);
        var everything = new TestSpec<Order>().IgnoreAllFilters().Asc(o => o.Number);

        Assert.False(byDefault.IgnoreQueryFilters);
        Assert.False(byDefault.IgnoreSoftDeleteFilter);
        Assert.True(withDeleted.IgnoreSoftDeleteFilter);
        Assert.False(withDeleted.IgnoreQueryFilters);
        Assert.True(everything.IgnoreQueryFilters);
        Assert.False(everything.IgnoreSoftDeleteFilter);

        Assert.Equal(["A-1", "A-3"], Numbers(await _orders.FindAsync(byDefault, Ct)));
        Assert.Equal(["A-1", "A-2", "A-3"], Numbers(await _orders.FindAsync(withDeleted, Ct))); // tenant filter kept
        Assert.Equal(["A-1", "A-2", "A-3", "B-1", "B-2"], Numbers(await _orders.FindAsync(everything, Ct)));

        Assert.Equal(2, await _orders.CountAsync(byDefault, Ct));
        Assert.Equal(3, await _orders.CountAsync(withDeleted, Ct));
        Assert.Equal(5, await _orders.CountAsync(everything, Ct));
        Assert.Equal(5, await _orders.CountAsync(new TestSpec<Order>().IgnoreSoftDelete().IgnoreAllFilters(), Ct)); // all wins

        var deletedOnly = new TestSpec<Order>(o => o.IsDeleted);
        Assert.False(await _orders.AnyAsync(deletedOnly, Ct));
        Assert.True(await _orders.AnyAsync(new TestSpec<Order>(o => o.IsDeleted).IgnoreSoftDelete(), Ct));
        Assert.False(await _orders.AnyAsync(new TestSpec<Order>(o => o.Tenant == 2).IgnoreSoftDelete(), Ct));
        Assert.True(await _orders.AnyAsync(new TestSpec<Order>(o => o.Tenant == 2).IgnoreAllFilters(), Ct));

        Assert.Equal("A-2", (await _orders.SingleOrDefaultAsync(new TestSpec<Order>(o => o.IsDeleted).IgnoreSoftDelete(), Ct))!.Number);
        Assert.Equal("A-2", (await _orders.FirstOrDefaultAsync(new TestSpec<Order>(o => o.IsDeleted).IgnoreSoftDelete(), Ct))!.Number);
        Assert.Equal("A-2", await _orders.FirstOrDefaultAsync(new TestSpec<Order>(o => o.IsDeleted).IgnoreSoftDelete(), o => o.Number, Ct));
        Assert.Equal(["A-2"], await _orders.FindAsync(new TestSpec<Order>(o => o.IsDeleted).IgnoreSoftDelete(), o => o.Number, Ct));

        var page = await _orders.FindPagedAsync(new TestSpec<Order>().IgnoreSoftDelete().Asc(o => o.Number).Page(0, 2), Ct);
        Assert.Equal(3, page.Count);
        Assert.Equal(["A-1", "A-2"], Numbers(page.Items));
    }

    [Fact]
    public async Task AnyAsync_and_CountAsync_apply_additional_criteria_and_search()
    {
        var spec = new TestSpec<Order>().Where(o => o.Priority > 0).Search("a-", o => o.Number);

        Assert.Equal(2, await _orders.CountAsync(spec, Ct));
        Assert.True(await _orders.AnyAsync(spec, Ct));
        Assert.False(await _orders.AnyAsync(new TestSpec<Order>().Search("zzz", o => o.Number), Ct));
        Assert.Equal(0, await _orders.CountAsync(new TestSpec<Order>().Where(o => o.Priority > 10), Ct));
    }

    [Fact]
    public async Task Search_is_case_insensitive_or_combined_and_converts_non_string_properties()
    {
        // Regression: a value-type search property (boxed to object by the selector type) made the query untranslatable
        var byNumber = new TestSpec<Order>().Search("A-3", o => o.Number, o => o.Priority);
        var byPriority = new TestSpec<Order>().Search("3", o => o.Priority).IgnoreAllFilters().Asc(o => o.Number);

        Assert.Equal("a-3", byNumber.SearchTerm!.ToLowerInvariant());
        Assert.Equal(2, byNumber.SearchProperties!.Count);
        Assert.Equal(["A-3"], Numbers(await _orders.FindAsync(byNumber, Ct)));
        Assert.Equal(["A-3", "B-1"], Numbers(await _orders.FindAsync(byPriority, Ct)));

        var page = await _orders.FindPagedAsync(new TestSpec<Order>().Search("a-", o => o.Number).Asc(o => o.Number).Page(0, 1), Ct);
        Assert.Equal(2, page.Count);
    }

    [Fact]
    public async Task Search_properties_may_contain_a_nested_lambda()
    {
        // Regression: the parameter replacer replaced every parameter, also the nested lambda's (n => n.Text), so
        // the search expression was invalid (ArgumentException: ParameterExpression of type 'OrderNote')
        var spec = new TestSpec<Order>().Search("FRAG", o => o.Notes.Select(n => n.Text).FirstOrDefault()!, o => o.Number);

        Assert.Equal(["A-1"], Numbers(await _orders.FindAsync(spec, Ct)));
        Assert.Equal(["A-3"], Numbers(await _orders.FindAsync(new TestSpec<Order>().Search("a-3", o => o.Notes.Select(n => n.Text).FirstOrDefault()!, o => o.Number), Ct)));
    }

    [Fact]
    public async Task The_search_term_is_sent_as_a_parameter_not_inlined_in_the_sql()
    {
        // Regression: the term was an Expression.Constant, so every term had its own SQL text (a new query plan per
        // term) and the term appeared in the SQL and in logs
        _host.Commands.Reset();

        var first = await _orders.FindAsync(new TestSpec<Order>().Search("zq-1", o => o.Number), Ct);
        var second = await _orders.FindAsync(new TestSpec<Order>().Search("a-3", o => o.Number), Ct);

        Assert.Empty(first);
        Assert.Equal(["A-3"], Numbers(second));
        var commands = _host.Commands.Commands;
        Assert.Equal(2, commands.Count);
        Assert.All(commands, sql => Assert.DoesNotContain("zq-1", sql));
        Assert.All(commands, sql => Assert.DoesNotContain("a-3", sql));
        Assert.Equal(commands[0], commands[1]); // one SQL text for every term
        Assert.Contains("zq-1", _host.Commands.ParameterValues.OfType<string>().Select(v => v.Trim('%')));
    }

    [Fact]
    public void ApplySearch_ignores_blank_terms_and_requires_properties()
    {
        var spec = new TestSpec<Order>().Search("  ", o => o.Number);
        Assert.Null(spec.SearchTerm);
        Assert.Null(spec.SearchProperties);

        Assert.Throws<ArgumentException>(() => new TestSpec<Order>().Search("x"));
    }

    [Fact]
    public async Task Includes_simple_string_and_collections_load_related_data()
    {
        var spec = new TestSpec<Order>(o => o.Number == "A-1").Inc(o => o.Customer!).IncPath("Notes").Inc(o => o.Lines);

        var order = (await _orders.FindAsync(spec, Ct)).Single();

        Assert.Equal("Ada", order.Customer!.Name);
        Assert.Equal(["fragile"], order.Notes.Select(n => n.Text));
        Assert.Equal(2, order.Lines.Count);
        Assert.Equal(new Address("Main St", "Izmir"), order.ShippingAddress);
        Assert.Equal(3, spec.Includes.Count + spec.IncludeStrings.Count);
    }

    [Fact]
    public async Task ThenInclude_chains_load_references_and_collections_at_every_level()
    {
        var spec = new TestSpec<Order>(o => o.Number == "A-1");
        spec.IncMany(o => o.Lines).ThenInclude(l => l.Product!).ThenInclude(p => p.Category!);
        spec.IncMany(o => o.Lines).ThenIncludeCollection(l => l.Tags);
        spec.IncRef(o => o.Customer!).ThenIncludeCollection(c => c.Orders);
        spec.Tracking(); // Customer -> Orders is a cycle, which EF Core allows only in tracking queries

        var order = (await _orders.FindAsync(spec, Ct)).Single();

        var lines = order.Lines.OrderBy(l => l.ProductId).ToList();
        Assert.Equal(["Alpha", "Beta"], lines.Select(l => l.Product!.Name));
        Assert.Equal(["Tools", "Toys"], lines.Select(l => l.Product!.Category!.Name));
        Assert.Equal(["big", "red"], lines[0].Tags.Select(t => t.Label).Order());
        Assert.Empty(lines[1].Tags);
        Assert.Equal(["A-1"], Numbers(order.Customer!.Orders));

        Assert.Equal(7, spec.IncludeExpressions.Count);
        Assert.True(spec.IncludeExpressions[0].IsCollection);
        Assert.Null(spec.IncludeExpressions[0].PreviousInclude);
        Assert.Same(spec.IncludeExpressions[0], spec.IncludeExpressions[1].PreviousInclude);
        Assert.Equal(typeof(Product), spec.IncludeExpressions[1].PropertyType);
        Assert.Equal(typeof(OrderLine), spec.IncludeExpressions[1].EntityType);
    }

    [Fact]
    public async Task Collection_ThenInclude_reference_loads_every_line_product()
    {
        _host.Db.OrderLines.Add(new OrderLine { OrderId = O4, ProductId = 3, Quantity = 1 });
        await _host.Db.SaveChangesAsync(Ct);
        _host.Db.ChangeTracker.Clear();
        var lineSpec = new TestSpec<Order>(o => o.Number == "A-3");
        lineSpec.IncMany(o => o.Lines).ThenInclude(l => l.Product!);

        var order = (await _orders.FindAsync(lineSpec, Ct)).Single();

        Assert.Equal(["Alpha", "Gamma"], order.Lines.Select(l => l.Product!.Name).Order());
    }

    [Fact]
    public async Task ClearIncludes_removes_all_include_kinds()
    {
        var spec = new TestSpec<Order>(o => o.Number == "A-1").Inc(o => o.Customer!).IncPath("Notes");
        spec.IncMany(o => o.Lines);
        spec.ClearInc();

        var order = (await _orders.FindAsync(spec, Ct)).Single();

        Assert.Null(order.Customer);
        Assert.Empty(order.Notes);
        Assert.Empty(order.Lines);
        Assert.Empty(spec.IncludeExpressions);
    }

    [Fact]
    public async Task Split_query_executes_one_command_per_collection_include()
    {
        var single = new TestSpec<Order>(o => o.Number == "A-1").Inc(o => o.Lines).Inc(o => o.Notes);
        var split = new TestSpec<Order>(o => o.Number == "A-1").Inc(o => o.Lines).Inc(o => o.Notes).Split();

        _host.Commands.Reset();
        var one = (await _orders.FindAsync(single, Ct)).Single();
        Assert.Equal(1, _host.Commands.Queries);

        _host.Commands.Reset();
        var three = (await _orders.FindAsync(split, Ct)).Single();
        Assert.Equal(3, _host.Commands.Queries);

        Assert.True(split.AsSplitQuery);
        Assert.Equal(one.Lines.Count, three.Lines.Count);
        Assert.Equal(["fragile"], three.Notes.Select(n => n.Text));
    }

    [Fact]
    public async Task Tracking_modes_control_change_tracking_and_identity_resolution()
    {
        var spec = new TestSpec<Order>().IgnoreSoftDelete();
        spec.IncMany(o => o.Lines).ThenInclude(l => l.Product!);

        var untracked = (await _orders.FindAsync(spec, Ct)).ToList();
        Assert.True(spec.DisableTracking);
        Assert.Empty(_host.Db.ChangeTracker.Entries());
        var alphas = untracked.SelectMany(o => o.Lines).Where(l => l.ProductId == 1).Select(l => l.Product).ToList();
        Assert.Equal(2, alphas.Count);
        Assert.NotSame(alphas[0], alphas[1]);

        var resolved = (await _orders.FindAsync(spec.IdentityResolution(), Ct)).ToList();
        Assert.True(spec.UseIdentityResolution);
        var resolvedAlphas = resolved.SelectMany(o => o.Lines).Where(l => l.ProductId == 1).Select(l => l.Product).ToList();
        Assert.Same(resolvedAlphas[0], resolvedAlphas[1]);
        Assert.Empty(_host.Db.ChangeTracker.Entries());

        _ = await _orders.FindAsync(spec.NoTracking(), Ct);
        Assert.Empty(_host.Db.ChangeTracker.Entries());

        var tracked = (await _orders.FindAsync(spec.Tracking(), Ct)).ToList();
        Assert.False(spec.DisableTracking);
        Assert.Equal(EntityState.Unchanged, _host.Db.Entry(tracked[0]).State);

        _host.Db.ChangeTracker.Clear();
        _ = await _orders.FindAsync(new TestSpec<Order>().TrackingAlias(), Ct);
        Assert.Equal(2, _host.Db.ChangeTracker.Entries<Order>().Count());
    }

    [Fact]
    public async Task Paging_by_index_or_skip_take_and_limit()
    {
        var all = new TestSpec<Order>().IgnoreAllFilters().Asc(o => o.Number);

        Assert.Equal(["A-3", "B-1"], Numbers(await _orders.FindAsync(new TestSpec<Order>().IgnoreAllFilters().Asc(o => o.Number).Page(1, 2), Ct)));
        Assert.Equal(["A-2", "A-3", "B-1"], Numbers(await _orders.FindAsync(new TestSpec<Order>().IgnoreAllFilters().Asc(o => o.Number).SkipTake(1, 3), Ct)));
        Assert.Equal(["A-1", "A-2"], Numbers(await _orders.FindAsync(all.Top(2), Ct)));
        Assert.Equal(2, all.Limit);

        // paging wins over the limit
        Assert.Equal(["B-2"], Numbers(await _orders.FindAsync(all.Page(4, 1), Ct)));
    }

    [Fact]
    public void Paging_and_limit_arguments_are_validated()
    {
        var spec = new TestSpec<Order>();

        Assert.Equal("pageIndex", Assert.Throws<ArgumentOutOfRangeException>(() => spec.Page(-1, 10)).ParamName);
        Assert.Equal("pageSize", Assert.Throws<ArgumentOutOfRangeException>(() => spec.Page(0, 0)).ParamName);
        Assert.Equal("skip", Assert.Throws<ArgumentException>(() => spec.SkipTake(-1, 10)).ParamName);
        Assert.Equal("take", Assert.Throws<ArgumentException>(() => spec.SkipTake(0, 0)).ParamName);
        Assert.Equal("count", Assert.Throws<ArgumentException>(() => spec.Top(0)).ParamName);
        Assert.False(spec.IsPagingEnabled);
    }

    [Fact]
    public async Task Specification_paging_is_validated_and_a_zero_take_is_rejected_before_querying()
    {
        // Regression: ApplyPagingByIndex overflowed into a negative Skip for a large index, BaseSpecification.ApplyPaging
        // accepted anything, and FindPagedAsync divided by zero for a custom specification with Take = 0
        var index = Assert.Throws<ArgumentOutOfRangeException>(() => new TestSpec<Order>().Page(int.MaxValue, 2));
        Assert.Equal("pageIndex", index.ParamName);
        Assert.Equal("pageSize", Assert.Throws<ArgumentOutOfRangeException>(() => new TestSpec<Order>().Page(0, 0)).ParamName);
        Assert.Equal("pageIndex", Assert.Throws<ArgumentOutOfRangeException>(() => new TestSpec<Order>().Page(-1, 2)).ParamName);
        Assert.Equal("skip", Assert.Throws<ArgumentOutOfRangeException>(() => new PagedProducts(-1, 1)).ParamName);
        Assert.Equal("take", Assert.Throws<ArgumentOutOfRangeException>(() => new PagedProducts(0, 0)).ParamName);

        var zeroTake = new ZeroTakeSpec();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _orders.FindPagedAsync(zeroTake, Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _orders.FindPagedAsync(zeroTake, o => o.Id, Ct));

        var last = await _orders.FindPagedAsync(new TestSpec<Order>().Asc(o => o.Number).Page(1, 1), Ct);
        Assert.Equal((1, 1, 2, 2), (last.Index, last.Size, last.Count, last.Pages));
    }

    private sealed class PagedProducts : FS.EntityFramework.Library.Specifications.BaseSpecification<Product>
    {
        public PagedProducts(int skip, int take) => ApplyPaging(skip, take);
    }

    /// <summary>A custom specification that reports paging enabled with Take = 0 (re-implements the interface member).</summary>
    private sealed class ZeroTakeSpec : DomainSpecification<Order>, FS.EntityFramework.Library.Domain.ISpecification<Order>
    {
        bool FS.EntityFramework.Library.Domain.ISpecification<Order>.IsPagingEnabled => true;
        public override bool IsSatisfiedBy(Order candidate) => true;
        public override System.Linq.Expressions.Expression<Func<Order, bool>> ToExpression() => _ => true;
    }

    [Fact]
    public async Task FindPagedAsync_returns_page_metadata_and_requires_paging()
    {
        var spec = new TestSpec<Order>().IgnoreAllFilters().Asc(o => o.Number).Page(1, 2);

        var page = await _orders.FindPagedAsync(spec, Ct);
        Assert.Equal(1, page.Index);
        Assert.Equal(2, page.Size);
        Assert.Equal(5, page.Count);
        Assert.Equal(3, page.Pages);
        Assert.Equal(["A-3", "B-1"], Numbers(page.Items));
        Assert.True(page.HasPrevious);
        Assert.True(page.HasNext);

        var projected = await _orders.FindPagedAsync(spec, o => o.Priority, Ct);
        Assert.Equal([3, 3], projected.Items);
        Assert.Equal(3, projected.Pages);

        var noPaging = new TestSpec<Order>();
        Assert.Contains("must have pagination enabled",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => _orders.FindPagedAsync(noPaging, Ct))).Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _orders.FindPagedAsync(noPaging, o => o.Id, Ct));
    }

    [Fact]
    public async Task Distinct_specification_counts_and_pages_distinct_rows()
    {
        var spec = new TestSpec<Order>().Unique().Asc(o => o.Number).Page(0, 10);

        Assert.True(spec.IsDistinct);
        var page = await _orders.FindPagedAsync(spec, Ct);
        Assert.Equal(2, page.Count);
        Assert.Equal(["A-1", "A-3"], Numbers(page.Items));
    }

    [Fact]
    public async Task Group_by_keeps_each_group_together_ordered_within_the_group()
    {
        // Regression: GroupBy(...).SelectMany(g => g) could not be translated by EF Core and always threw
        var spec = new TestSpec<Order>().IgnoreAllFilters().Group(o => o.Tenant).Desc(o => o.Number);

        Assert.NotNull(spec.GroupBy);
        Assert.Equal(["A-3", "A-2", "A-1", "B-2", "B-1"], Numbers(await _orders.FindAsync(spec, Ct)));
        Assert.Equal(["A-1", "A-2", "A-3", "B-1", "B-2"],
            Numbers(await _orders.FindAsync(new TestSpec<Order>().IgnoreAllFilters().Group(o => o.Number), Ct)));
    }

    [Fact]
    public async Task Selector_specification_projects_with_FindWithSelectorAsync()
    {
        var spec = new TestSpec<Order>().Asc(o => o.Number).Project(o => o.Number + "!");

        Assert.Equal(typeof(string), spec.SelectorResultType);
        Assert.True(spec.DisableTracking);
        Assert.Equal(["A-1!", "A-3!"], await _orders.FindWithSelectorAsync<string>(spec, Ct));

        var wrongType = await Assert.ThrowsAsync<InvalidOperationException>(() => _orders.FindWithSelectorAsync<int>(spec, Ct));
        Assert.Contains("returns String but Int32 was requested", wrongType.Message);

        var noSelector = await Assert.ThrowsAsync<InvalidOperationException>(() => _orders.FindWithSelectorAsync<string>(new TestSpec<Order>(), Ct));
        Assert.Contains("does not have a selector defined", noSelector.Message);
    }

    [Fact]
    public async Task Single_and_first_semantics()
    {
        Assert.Equal("A-1", (await _orders.FirstOrDefaultAsync(new TestSpec<Order>().Asc(o => o.Number), Ct))!.Number);
        Assert.Null(await _orders.FirstOrDefaultAsync(new TestSpec<Order>(o => o.Number == "none"), Ct));
        Assert.Null(await _orders.FirstOrDefaultAsync(new TestSpec<Order>(o => o.Number == "none"), o => o.Number, Ct));

        Assert.Equal("A-3", (await _orders.SingleOrDefaultAsync(new TestSpec<Order>(o => o.Priority == 3), Ct))!.Number);
        Assert.Null(await _orders.SingleOrDefaultAsync(new TestSpec<Order>(o => o.Priority == 99), Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _orders.SingleOrDefaultAsync(new TestSpec<Order>(), Ct));
    }

    [Fact]
    public async Task Query_tag_is_sent_with_the_sql()
    {
        var spec = new TestSpec<Order>().Tag("orders-by-test").Tag("   ");

        _host.Commands.Reset();
        _ = await _orders.FindAsync(spec, Ct);

        Assert.Equal("orders-by-test", spec.QueryTag);
        Assert.Contains("-- orders-by-test", _host.Commands.Commands.Single());
    }

    [Fact]
    public async Task Criteria_helpers_add_conditionally_and_clear()
    {
        var spec = new TestSpec<Order>().WhereIf(false, o => o.Priority == 99).WhereIf(true, o => o.Priority == 3);
        Assert.Single(spec.AdditionalCriteria);
        Assert.Equal(["A-3"], Numbers(await _orders.FindAsync(spec, Ct)));

        spec.ClearWhere();
        Assert.Equal(2, (await _orders.FindAsync(spec, Ct)).Count());
    }

    [Fact]
    public async Task GetById_variants_and_GetByIdRequiredAsync()
    {
        var order = await _orders.GetByIdAsync(O1, [o => o.Lines], cancellationToken: Ct);
        Assert.Equal(2, order!.Lines.Count);
        Assert.Equal(EntityState.Unchanged, _host.Db.Entry(order).State);

        Assert.Equal("A-3", await _orders.GetByIdAsync(O4, o => o.Number, Ct));
        Assert.Null(await _orders.GetByIdAsync(O2, cancellationToken: Ct)); // soft deleted

        Assert.Same(order, await _orders.GetByIdRequiredAsync(O1, cancellationToken: Ct));
        var ex = await Assert.ThrowsAsync<AggregateNotFoundException>(() => _orders.GetByIdRequiredAsync(O3, cancellationToken: Ct));
        Assert.Equal("AGGREGATE_NOT_FOUND", ex.ErrorCode);
        Assert.Equal($"Order with ID '{O3}' was not found", ex.Message);
        Assert.NotNull(ex.Details);
    }

    [Fact]
    public async Task Add_update_and_remove_are_saved_by_the_unit_of_work()
    {
        var order = new Order { Number = "A-9" };
        await _orders.AddAsync(order, Ct);
        await _host.UnitOfWork.SaveChangesAsync(Ct);
        Assert.True(await _host.FreshContext().Orders.AnyAsync(o => o.Number == "A-9", Ct));

        _host.Db.ChangeTracker.Clear();
        order.Priority = 7;
        await _orders.UpdateAsync(order, Ct);
        await _host.UnitOfWork.SaveChangesAsync(Ct);
        Assert.Equal(7, (await _host.FreshContext().Orders.SingleAsync(o => o.Number == "A-9", Ct)).Priority);

        await _orders.RemoveAsync(order, Ct);
        await _host.UnitOfWork.SaveChangesAsync(Ct);
        // no audit interceptor here: the soft delete conversion is part of WithAudit(), so this is a hard delete
        Assert.False(await _host.FreshContext().Orders.IgnoreQueryFilters().AnyAsync(o => o.Number == "A-9", Ct));
    }

    [Fact]
    public async Task Directly_constructed_repository_honours_the_split_query_flag()
    {
        // Direct construction (not from DI) uses the same code path
        var repository = new DomainRepository<Order, Guid>(_host.UnitOfWork, _host.Db);

        Assert.Equal(2, await repository.CountAsync(new TestSpec<Order>().Split(), Ct));
    }

    [Fact]
    public async Task Composite_specifications_combine_expressions_and_in_memory_checks()
    {
        var priority3 = new TestSpec<Order>(o => o.Priority == 3);
        var numberA1 = new TestSpec<Order>(o => o.Number == "A-1");
        var startsWithA = new TestSpec<Order>().Where(o => o.Number.StartsWith("A"));

        var or = priority3.Or(numberA1);
        var and = priority3.And(numberA1);
        var not = priority3.Not();

        Assert.Equal(["A-1", "A-3"], Numbers(await _orders.FindAsync(or, Ct)).Order());
        Assert.Empty(await _orders.FindAsync(and, Ct));
        Assert.Equal(["A-1"], Numbers(await _orders.FindAsync(not, Ct)));
        Assert.Equal(["A-3"], Numbers(await _orders.FindAsync(priority3.And(numberA1.Not()), Ct)));

        var sample = new Order { Number = "A-1", Priority = 3 };
        Assert.True(or.IsSatisfiedBy(sample));
        Assert.True(and.IsSatisfiedBy(sample));
        Assert.False(not.IsSatisfiedBy(sample));
        Assert.False(and.IsSatisfiedBy(new Order { Number = "A-1", Priority = 1 }));
        Assert.False(or.IsSatisfiedBy(new Order { Number = "X", Priority = 1 }));
        Assert.True(startsWithA.And(priority3).IsSatisfiedBy(sample));
        Assert.False(startsWithA.And(priority3).IsSatisfiedBy(new Order { Number = "B-1", Priority = 3 }));

        Func<Order, bool> asDelegate = priority3;
        Assert.True(asDelegate(sample));
    }

    [Fact]
    public void In_memory_checks_compile_additional_criteria_once_and_follow_later_criteria_changes()
    {
        var operand = new TestSpec<Order>(o => o.Priority == 3).Where(o => o.Number.StartsWith("A"));
        var combined = operand.And(new TestSpec<Order>());
        var sample = new Order { Number = "A-1", Priority = 3 };
        var cache = typeof(DomainSpecification<Order>).GetField("_compiledAdditionalCriteria",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        Assert.True(combined.IsSatisfiedBy(sample));
        var compiled = cache.GetValue(operand);
        Assert.True(combined.IsSatisfiedBy(sample));
        Assert.NotNull(compiled);
        Assert.Same(compiled, cache.GetValue(operand));

        // Criteria added or cleared after an evaluation are not hidden by the cache
        operand.Where(o => o.Number == "Z");
        Assert.False(combined.IsSatisfiedBy(sample));
        operand.ClearWhere();
        Assert.True(combined.IsSatisfiedBy(new Order { Number = "B-1", Priority = 3 }));
        operand.WhereIf(true, o => o.Number == "Z");
        Assert.False(combined.IsSatisfiedBy(sample));
    }

    [Fact]
    public void Specification_argument_validation()
    {
        var spec = new TestSpec<Order>();

        Assert.Throws<ArgumentNullException>(() => spec.Inc(null!));
        Assert.Throws<ArgumentNullException>(() => spec.IncRef<Customer>(null!));
        Assert.Throws<ArgumentNullException>(() => spec.IncMany<OrderLine>(null!));
        Assert.Throws<ArgumentNullException>(() => spec.IncMany(o => o.Lines).ThenInclude<Product>(null!));
        Assert.Throws<ArgumentNullException>(() => spec.IncMany(o => o.Lines).ThenIncludeCollection<LineTag>(null!));
        Assert.Throws<ArgumentException>(() => spec.IncPath(" "));
        Assert.Throws<ArgumentNullException>(() => spec.Incs(null!));
        Assert.Throws<ArgumentNullException>(() => spec.IncPaths(null!));
        Assert.Throws<ArgumentNullException>(() => spec.Asc(null!));
        Assert.Throws<ArgumentNullException>(() => spec.Desc(null!));
        Assert.Throws<ArgumentNullException>(() => spec.Project<string>(null!));
        Assert.Throws<ArgumentNullException>(() => spec.Group(null!));
        Assert.Throws<ArgumentNullException>(() => spec.Where(null!));
        Assert.Throws<ArgumentNullException>(() => spec.WhereIf(true, null!));
        spec.WhereIf(false, null!); // not evaluated when the condition is false

        spec.Incs(o => o.Customer!, null!).IncPaths("Notes", " ", null!);
        Assert.Single(spec.Includes);
        Assert.Equal(["Notes"], spec.IncludeStrings);
    }
}
