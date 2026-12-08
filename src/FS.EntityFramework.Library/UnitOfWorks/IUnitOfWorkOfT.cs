using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.UnitOfWorks;

/// <summary>
/// A unit of work over the context <typeparamref name="TContext"/>. <c>AddFSEntityFramework&lt;TContext&gt;()</c>
/// registers one per context (scoped); use it when an application has more than one context. The untyped
/// <see cref="IUnitOfWork"/> is the one of the first configured context.
/// </summary>
/// <typeparam name="TContext">The context type.</typeparam>
public interface IUnitOfWork<TContext> : IUnitOfWork
    where TContext : DbContext;
