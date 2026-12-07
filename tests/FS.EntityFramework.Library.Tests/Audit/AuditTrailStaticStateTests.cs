using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using FS.EntityFramework.Library.Interceptors;

namespace FS.EntityFramework.Library.Tests.Audit;

/// <summary>
/// <c>FSContextStateResetter</c> calls <c>AuditTrailInterceptor.Reset</c> for every pooled context, with or without
/// change history, so the type's static initialization runs in applications that never use change history and may
/// disable the reflection serializer (<c>JsonSerializerIsReflectionEnabledByDefault=false</c>, trimmed apps).
/// </summary>
public sealed class AuditTrailStaticStateTests
{
    [Theory]
    [InlineData("GeneratedJson", "\"<generated>\"")]
    [InlineData("MaskedJson", "\"***\"")]
    public void Static_placeholders_are_parsed_not_serialized(string field, string expectedRawText)
    {
        // Initializing the type must not need JsonSerializer: the placeholders are parsed JSON
        var element = (JsonElement)typeof(AuditTrailInterceptor)
            .GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        Assert.Equal(expectedRawText, element.GetRawText());
        Assert.Equal(JsonValueKind.String, element.ValueKind);
    }

    [Fact]
    public void Static_initialization_runs_with_the_reflection_serializer_disabled()
    {
        // JsonSerializer reads JsonSerializerIsReflectionEnabledByDefault once per loaded copy of System.Text.Json, and
        // this process's copy has long read it. A private copy of System.Text.Json and of the library, in a collectible
        // load context, reads the switch afresh: there the type's static initialization runs as in an application
        // that disabled the reflection serializer, and any JsonSerializer call without a resolver throws
        const string Switch = "System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault";
        Assert.True(JsonSerializer.IsReflectionEnabledByDefault); // this process's copy is initialized (and stays so)

        var context = new PrivateJsonLoadContext();
        try
        {
            var library = context.LoadFromAssemblyPath(typeof(AuditTrailInterceptor).Assembly.Location);
            var privateJson = context.LoadFromAssemblyPath(typeof(JsonSerializer).Assembly.Location);
            var interceptor = library.GetType(typeof(AuditTrailInterceptor).FullName!, throwOnError: true)!;

            AppContext.SetSwitch(Switch, false);
            try
            {
                var serializer = privateJson.GetType(typeof(JsonSerializer).FullName!, throwOnError: true)!;
                Assert.False((bool)serializer.GetProperty(nameof(JsonSerializer.IsReflectionEnabledByDefault))!.GetValue(null)!);

                // Throws TypeInitializationException if the static fields need the reflection serializer
                RuntimeHelpers.RunClassConstructor(interceptor.TypeHandle);
            }
            finally
            {
                AppContext.SetSwitch(Switch, true);
            }

            var generated = interceptor.GetField("GeneratedJson", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            Assert.Same(privateJson, generated.GetType().Assembly);
            Assert.Equal("<generated>", generated.ToString()); // JsonElement.ToString() of a string is its value
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>Loads System.Text.Json and the library privately; everything else binds to the default context.</summary>
    private sealed class PrivateJsonLoadContext() : AssemblyLoadContext(nameof(PrivateJsonLoadContext), isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName) =>
            assemblyName.Name == typeof(JsonSerializer).Assembly.GetName().Name
                ? LoadFromAssemblyPath(typeof(JsonSerializer).Assembly.Location)
                : null;
    }

    [Fact]
    public void Reset_without_pending_state_is_a_no_op()
    {
        AuditTrailInterceptor.Reset(null);
        using var host = TestHost.Build();
        AuditTrailInterceptor.Reset(host.Db);
    }
}
