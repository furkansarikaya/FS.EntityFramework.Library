using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.Paging;

/// <summary>
/// Extension methods for IQueryable to provide pagination functionality
/// </summary>
public static class IQueryablePaginateExtensions
{
    /// <summary>
    /// Converts an IQueryable to a paginated result asynchronously
    /// </summary>
    /// <typeparam name="T">The type of items in the queryable</typeparam>
    /// <param name="source">The source queryable</param>
    /// <param name="index">The zero-based page index (the first page is 0, or <paramref name="from"/> when it is set).
    /// Note that <c>QueryableExtensions.ApplyPaging</c> is one-based.</param>
    /// <param name="size">The page size (greater than zero)</param>
    /// <param name="from">The starting index (default: 0)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A paginated result</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="index"/> or <paramref name="from"/> is negative, <paramref name="size"/> is not positive, or the
    /// offset of the page (<c>(index - from) * size</c>) does not fit in an <see cref="int"/>.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="from"/> is greater than <paramref name="index"/>.</exception>
    public static async Task<IPaginate<T>> ToPaginateAsync<T>(this IQueryable<T> source, int index, int size,
        int from = 0,
        CancellationToken cancellationToken = default)
    {
        var skip = Skip(index, size, from);

        var count = await source.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await source.Skip(skip).Take(size).ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        Paginate<T> list = new()
        {
            Index = index,
            Size = size,
            From = from,
            Count = count,
            Items = items,
            Pages = PageCount(count, size)
        };
        return list;
    }

    /// <summary>
    /// Converts an IQueryable to a paginated result synchronously
    /// </summary>
    /// <typeparam name="T">The type of items in the queryable</typeparam>
    /// <param name="source">The source queryable</param>
    /// <param name="index">The zero-based page index (the first page is 0, or <paramref name="from"/> when it is set).
    /// Note that <c>QueryableExtensions.ApplyPaging</c> is one-based.</param>
    /// <param name="size">The page size (greater than zero)</param>
    /// <param name="from">The starting index (default: 0)</param>
    /// <returns>A paginated result</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="index"/> or <paramref name="from"/> is negative, <paramref name="size"/> is not positive, or the
    /// offset of the page (<c>(index - from) * size</c>) does not fit in an <see cref="int"/>.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="from"/> is greater than <paramref name="index"/>.</exception>
    public static IPaginate<T> ToPaginate<T>(this IQueryable<T> source, int index, int size,
        int from = 0)
    {
        var skip = Skip(index, size, from);

        var count = source.Count();
        var items = source.Skip(skip).Take(size).ToList();
        Paginate<T> list = new()
        {
            Index = index,
            Size = size,
            From = from,
            Count = count,
            Items = items,
            Pages = PageCount(count, size)
        };
        return list;
    }

    /// <summary>
    /// Validates the paging arguments and returns the number of rows before the page. Checked before the query runs:
    /// a zero size made <c>Pages</c> <see cref="int.MaxValue"/>, negative values reached the database, and a large
    /// index overflowed into a negative offset.
    /// </summary>
    /// <param name="index">The page index.</param>
    /// <param name="size">The page size.</param>
    /// <param name="from">The index of the first page.</param>
    /// <param name="indexName">The caller's name of <paramref name="index"/> (the exception's <c>ParamName</c>).</param>
    /// <param name="sizeName">The caller's name of <paramref name="size"/> (the exception's <c>ParamName</c>).</param>
    internal static int Skip(int index, int size, int from, string indexName = "index", string sizeName = "size")
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index, indexName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size, sizeName);
        ArgumentOutOfRangeException.ThrowIfNegative(from);
        if (from > index) throw new ArgumentException($"From: {from} > Index: {index}, must from <= Index");

        var skip = (long)(index - from) * size;
        if (skip > int.MaxValue)
            throw new ArgumentOutOfRangeException(indexName, index,
                $"The page offset ({index - from} * {size}) is larger than {int.MaxValue}.");
        return (int)skip;
    }

    /// <summary>The number of pages of <paramref name="size"/> items needed for <paramref name="count"/> items.</summary>
    internal static int PageCount(int count, int size) => count / size + (count % size == 0 ? 0 : 1);
}
