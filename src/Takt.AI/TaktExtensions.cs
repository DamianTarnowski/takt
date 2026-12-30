using Microsoft.Extensions.AI;

namespace Takt.AI;

/// <summary>Adds Takt to a speech-to-text client.</summary>
public static class TaktExtensions
{
    internal const string Key = "takt";

    /// <summary>Puts Takt in front of the client. See <see cref="TaktSpeechToTextClient"/>.</summary>
    /// <param name="builder">The builder.</param>
    /// <param name="options">Limits, the length of parts and the rest; null for the defaults.</param>
    public static SpeechToTextClientBuilder UseTakt(this SpeechToTextClientBuilder builder, TaktOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Use(inner => new TaktSpeechToTextClient(inner, options));
    }

    /// <summary>What Takt found in the recording and what it sent; null when the response did not go through Takt.</summary>
    public static TaktReport? GetTaktReport(this SpeechToTextResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return Report(response.AdditionalProperties);
    }

    /// <summary>The same for streaming. Only the last update has it.</summary>
    public static TaktReport? GetTaktReport(this SpeechToTextResponseUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        return Report(update.AdditionalProperties);
    }

    private static TaktReport? Report(AdditionalPropertiesDictionary? properties) =>
        properties is not null && properties.TryGetValue(Key, out var value) ? value as TaktReport : null;
}
