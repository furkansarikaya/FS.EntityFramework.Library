using System.Linq.Expressions;
using FS.EntityFramework.Library.Domain;

namespace FS.EntityFramework.Library.Tests.Infrastructure;

/// <summary>
/// A DomainSpecification whose protected configuration methods are exposed under short public names, so each test
/// builds exactly the specification it needs.
/// </summary>
public sealed class TestSpec<T> : DomainSpecification<T>
{
    private readonly Expression<Func<T, bool>> _criteria;
    private readonly Func<T, bool> _compiled;

    public TestSpec(Expression<Func<T, bool>>? criteria = null)
    {
        _criteria = criteria ?? (_ => true);
        _compiled = _criteria.Compile();
    }

    public override bool IsSatisfiedBy(T candidate) => _compiled(candidate);
    public override Expression<Func<T, bool>> ToExpression() => _criteria;

    public TestSpec<T> Inc(Expression<Func<T, object>> include) => Chain(AddInclude(include));
    public TestSpec<T> IncPath(string include) => Chain(AddInclude(include));
    public TestSpec<T> Incs(params Expression<Func<T, object>>[] includes) => Chain(AddIncludes(includes));
    public TestSpec<T> IncPaths(params string[] includes) => Chain(AddIncludes(includes));
    public IIncludeBuilder<T, TProperty> IncRef<TProperty>(Expression<Func<T, TProperty>> include) where TProperty : class => Include(include);
    public IIncludeBuilder<T, TProperty> IncMany<TProperty>(Expression<Func<T, IEnumerable<TProperty>>> include) where TProperty : class => IncludeCollection(include);
    public TestSpec<T> ClearInc() => Chain(ClearIncludes());

    public TestSpec<T> Asc(Expression<Func<T, object>> key) => Chain(AddOrderBy(key));
    public TestSpec<T> Desc(Expression<Func<T, object>> key) => Chain(AddOrderByDescending(key));
    public TestSpec<T> ClearOrder() => Chain(ClearOrdering());

    public TestSpec<T> Page(int index, int size) => Chain(ApplyPagingByIndex(index, size));
    public TestSpec<T> SkipTake(int skip, int take) => Chain(ApplyPagingBySkipAndTake(skip, take));
    public TestSpec<T> Top(int count) => Chain(ApplyLimit(count));

    public TestSpec<T> Tracking() => Chain(EnableTracking());
    public TestSpec<T> TrackingAlias() => Chain(AsTracking());
    public TestSpec<T> NoTracking() => Chain(AsNoTracking());
    public TestSpec<T> IdentityResolution() => Chain(AsNoTrackingWithIdentityResolution());

    public TestSpec<T> Project<TResult>(Expression<Func<T, TResult>> selector) => Chain(ApplySelector(selector));
    public TestSpec<T> IgnoreSoftDelete() => Chain(ApplyIgnoreSoftDeleteFilter());
    public TestSpec<T> IgnoreAllFilters() => Chain(ApplyIgnoreQueryFilters());
    public TestSpec<T> Split() => Chain(EnableSplitQuery());
    public TestSpec<T> Unique() => Chain(ApplyDistinct());
    public TestSpec<T> Group(Expression<Func<T, object>> key) => Chain(ApplyGroupBy(key));
    public TestSpec<T> Search(string term, params Expression<Func<T, object>>[] properties) => Chain(ApplySearch(term, properties));
    public TestSpec<T> Where(Expression<Func<T, bool>> criteria) => Chain(AddCriteria(criteria));
    public TestSpec<T> WhereIf(bool condition, Expression<Func<T, bool>> criteria) => Chain(AddCriteriaIf(condition, criteria));
    public TestSpec<T> ClearWhere() => Chain(ClearCriteria());
    public TestSpec<T> Tag(string tag) => Chain(TagWith(tag));

    private TestSpec<T> Chain(DomainSpecification<T> self)
    {
        Assert.Same(this, self); // every configuration method returns the specification itself
        return this;
    }
}
