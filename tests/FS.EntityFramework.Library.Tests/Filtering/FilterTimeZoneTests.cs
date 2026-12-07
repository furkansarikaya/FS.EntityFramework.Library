using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.Models;

namespace FS.EntityFramework.Library.Tests.Filtering;

/// <summary>
/// Date and time filter values are UTC whatever the machine's time zone: each test runs under a non-UTC, non-whole-hour
/// local zone (the CI runner is UTC, where reading a value as local time cannot be told apart from UTC).
/// </summary>
[Collection(LocalTimeZoneCollection.Name)]
public sealed class FilterTimeZoneTests
{
    private static T ParsedValue<T>(string value)
    {
        // eq builds x.Prop == value; the value is the captured parameter of the comparison
        var filter = new FilterModel { Filters = [new FilterItem { Field = "Value", Operator = "eq", Value = value }] };
        var body = (System.Linq.Expressions.BinaryExpression)FilterExpressionBuilder.BuildFilterExpression<Holder<T>>(filter).Body;
        return System.Linq.Expressions.Expression.Lambda<Func<T>>(body.Right).Compile()();
    }

    [Theory]
    [InlineData("2030-01-02T03:04:05")]          // no offset: taken as UTC
    [InlineData("2030-01-02T03:04:05Z")]
    [InlineData("2030-01-02T08:49:05+05:45")]
    [InlineData("2030-01-01T21:04:05-06:00")]
    public void DateTimeOffset_values_without_an_offset_are_UTC(string value)
    {
        using var zone = LocalTimeZone.Kathmandu();

        Assert.Equal(new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero), ParsedValue<DateTimeOffset>(value));
        if (value.Length == 19) // no designator: UTC, not the local +05:45
            Assert.Equal(TimeSpan.Zero, ParsedValue<DateTimeOffset>(value).Offset);
    }

    [Theory]
    [InlineData("2030-01-02T03:04:05")]
    [InlineData("2030-01-02T03:04:05Z")]
    [InlineData("2030-01-02T08:49:05+05:45")]
    [InlineData("2030-01-01T21:04:05-06:00")]
    public void DateTime_values_are_UTC_with_the_same_instant(string value)
    {
        // Regression: DateTimeStyles.None made "...Z" a Local DateTime in the machine's zone and a value without a
        // designator Unspecified (PostgreSQL timestamptz rejects both; SQL Server results shifted by the offset)
        using var zone = LocalTimeZone.Kathmandu();

        var parsed = ParsedValue<DateTime>(value);
        Assert.Equal(DateTimeKind.Utc, parsed.Kind);
        Assert.Equal(new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc), parsed);

        var nullable = ParsedValue<DateTime?>(value);
        Assert.Equal(DateTimeKind.Utc, nullable!.Value.Kind);
        Assert.Equal(parsed, nullable);
    }

    [Fact]
    public void Dates_and_unparsable_values_are_UTC_too()
    {
        using var zone = LocalTimeZone.Kathmandu();

        Assert.Equal(new DateTime(2030, 1, 15, 0, 0, 0, DateTimeKind.Utc), ParsedValue<DateTime>("2030-01-15"));
        Assert.Equal(DateTimeKind.Utc, ParsedValue<DateTime>("2030-01-15").Kind);
        Assert.Equal(DateTimeKind.Utc, ParsedValue<DateTime>("not a date").Kind);
        Assert.Equal(DateTime.MinValue, ParsedValue<DateTime>("not a date"));
    }

    private sealed class Holder<T>
    {
        public T Value { get; set; } = default!;
    }
}
