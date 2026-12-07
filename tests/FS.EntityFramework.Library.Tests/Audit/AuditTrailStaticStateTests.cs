using System.Reflection;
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
    public void Reset_without_pending_state_is_a_no_op()
    {
        AuditTrailInterceptor.Reset(null);
        using var host = TestHost.Build();
        AuditTrailInterceptor.Reset(host.Db);
    }
}
