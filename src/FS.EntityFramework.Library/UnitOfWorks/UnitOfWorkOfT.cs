using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FS.EntityFramework.Library.UnitOfWorks;

/// <summary>
/// The <see cref="UnitOfWork"/> over the context <typeparamref name="TContext"/>, registered as
/// <see cref="IUnitOfWork{TContext}"/> by <c>AddFSEntityFramework&lt;TContext&gt;()</c>.
/// </summary>
/// <typeparam name="TContext">The context type.</typeparam>
/// <param name="context">The context instance.</param>
/// <param name="serviceProvider">The service provider of the scope that resolved the unit of work.</param>
/// <param name="logger">Optional logger for errors swallowed during dispose.</param>
public class UnitOfWork<TContext>(
    TContext context, IServiceProvider serviceProvider, ILogger<UnitOfWork>? logger = null)
    : UnitOfWork(context, serviceProvider, logger), IUnitOfWork<TContext>
    where TContext : DbContext;
