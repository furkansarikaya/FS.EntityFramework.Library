using System.Linq.Expressions;
using FS.EntityFramework.Library.Domain;
using FS.EntityFramework.Library.Models;
using FS.EntityFramework.Library.Tests.Infrastructure;

namespace FS.EntityFramework.Library.Tests.Domain;

/// <summary>
/// The span-params APIs keep their array overloads: arrays, <see langword="null"/> and method groups bind to the
/// array overload (as before) and individual arguments bind to the allocation-free span overload.
/// </summary>
public sealed class ParamsSpanCompatibilityTests
{
    [Fact]
    public void Individual_arguments_arrays_and_null_each_bind_to_the_expected_overload()
    {
        var builder = FilterBuilder<Product>.Create();
        Assert.Equal("1,2", builder.WhereIn(p => p.Id, 1, 2).Build().Filters.Single().Value);
        Assert.Equal("1,2", FilterBuilder<Product>.Create().WhereIn(p => p.Id, new object?[] { 1, 2 }).Build().Filters.Single().Value);
        Assert.Equal(string.Empty, FilterBuilder<Product>.Create().WhereIn(p => p.Id).Build().Filters.Single().Value);

        // A null array is rejected as before; it does not silently become an empty set
        Assert.Throws<ArgumentNullException>(() => FilterBuilder<Product>.Create().WhereIn(p => p.Id, null!));
        Assert.Throws<ArgumentNullException>(() => FilterBuilder<Product>.Create().WhereNotIn(p => p.Id, null!));
        Assert.Throws<ArgumentNullException>(() => DomainGuard.Against((IBusinessRule[])null!));
    }

    [Fact]
    public void Array_overloads_stay_usable_as_method_groups_and_inside_expression_trees()
    {
        var builder = FilterBuilder<Product>.Create();
        Func<Expression<Func<Product, object?>>, object[], FilterBuilder<Product>> whereIn = builder.WhereIn;
        Assert.Equal("5", whereIn(p => p.Id, [5]).Build().Filters.Single().Value);

        Action<IBusinessRule[]> against = DomainGuard.Against;
        against([new QuantityMustBePositiveRule(1)]);

        // Expression trees cannot hold a span; the array form compiles and runs
        object[] values = [7, 8];
        Expression<Func<FilterBuilder<Product>>> tree = () => FilterBuilder<Product>.Create().WhereIn(p => p.Id, values);
        Assert.Equal("7,8", tree.Compile()().Build().Filters.Single().Value);
    }

    [Fact]
    public void Business_rules_are_checked_through_both_overloads()
    {
        Assert.Throws<BusinessRuleValidationException>(() => DomainGuard.Against(new QuantityMustBePositiveRule(0)));
        Assert.Throws<BusinessRuleValidationException>(() =>
            DomainGuard.Against([new QuantityMustBePositiveRule(1), new QuantityMustBePositiveRule(0)]));
    }

    [Fact]
    public void CheckRule_array_overload_checks_every_rule_and_rejects_null()
    {
        var order = new Order();

        order.CheckQuantities(new QuantityMustBePositiveRule(1), new QuantityMustBePositiveRule(2));
        order.CheckQuantities();
        Assert.Throws<BusinessRuleValidationException>(() =>
            order.CheckQuantities(new QuantityMustBePositiveRule(1), new QuantityMustBePositiveRule(0)));
        Assert.Throws<ArgumentNullException>(() => order.CheckQuantities(null!));
    }
}
