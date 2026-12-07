namespace FS.EntityFramework.Library.Paging;

/// <summary>
/// Implementation of IPaginate that provides pagination functionality
/// </summary>
/// <typeparam name="T">The type of items in the paginated collection</typeparam>
public class Paginate<T> : IPaginate<T>
{
    /// <summary>
    /// Initializes a new empty instance of the Paginate class
    /// </summary>
    internal Paginate()
    {
        Items = new T[0];
    }

    /// <summary>The index of the first page (0 or 1). <c>ToPaginate</c> and the repositories use 0 by default.</summary>
    public int From { get; set; }

    /// <summary>The index of the current page, counted from <see cref="From"/>.</summary>
    public int Index { get; set; }

    /// <summary>The requested number of items per page; the last page can hold fewer.</summary>
    public int Size { get; set; }

    /// <summary>The total number of items across all pages.</summary>
    public int Count { get; set; }

    /// <summary>The total number of pages: <see cref="Count"/> divided by <see cref="Size"/>, rounded up.</summary>
    public int Pages { get; set; }

    /// <summary>The items of the current page. Empty for a result created by <see cref="Paginate.Empty{T}"/>.</summary>
    public IList<T> Items { get; set; }

    /// <summary><see langword="true"/> when the current page is after the first page (<c>Index - From &gt; 0</c>).</summary>
    public bool HasPrevious => Index - From > 0;

    /// <summary><see langword="true"/> when pages remain after the current one (<c>Index - From + 1 &lt; Pages</c>).</summary>
    public bool HasNext => Index - From + 1 < Pages;
}

internal class Paginate<TSource, TResult> : IPaginate<TResult>
{
    public Paginate(IPaginate<TSource> source, Func<IEnumerable<TSource>, IEnumerable<TResult>> converter)
    {
        Index = source.Index;
        Size = source.Size;
        From = source.From;
        Count = source.Count;
        Pages = source.Pages;

        Items = new List<TResult>(converter(source.Items));
    }

    public int Index { get; }

    public int Size { get; }

    public int Count { get; }

    public int Pages { get; }

    public int From { get; }

    public IList<TResult> Items { get; }

    public bool HasPrevious => Index - From > 0;

    public bool HasNext => Index - From + 1 < Pages;
}

/// <summary>
/// Static methods for creating paginated results
/// </summary>
public static class Paginate
{
    /// <summary>
    /// Creates an empty paginated result
    /// </summary>
    /// <typeparam name="T">The type of items</typeparam>
    /// <returns>An empty paginated result</returns>
    public static IPaginate<T> Empty<T>()
    {
        return new Paginate<T>();
    }

    /// <summary>
    /// Creates a paginated result by converting from another paginated result
    /// </summary>
    /// <typeparam name="TResult">The result type</typeparam>
    /// <typeparam name="TSource">The source type</typeparam>
    /// <param name="source">The source paginated result</param>
    /// <param name="converter">The conversion function</param>
    /// <returns>A converted paginated result</returns>
    public static IPaginate<TResult> From<TResult, TSource>(IPaginate<TSource> source,
                                                            Func<IEnumerable<TSource>, IEnumerable<TResult>> converter)
    {
        return new Paginate<TSource, TResult>(source, converter);
    }
}