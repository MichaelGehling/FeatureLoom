using FeatureLoom.DependencyInversion;
using System;
using System.Collections.Generic;
using System.Text;

namespace FeatureLoom.Serialization;

/// <summary>
/// Provides shared default JSON serializer and deserializer instances, backed by the <see cref="JsonHelperService"/> service.
/// </summary>
public static class JsonHelper
{
    /// <summary>
    /// The default serializer (indented formatting unless replaced). Setting it replaces the instance in the current <see cref="JsonHelperService"/>.
    /// </summary>
    public static JsonSerializer DefaultSerializer { get => Service<JsonHelperService>.Instance.DefaultSerializer; set => Service<JsonHelperService>.Instance.DefaultSerializer = value; }
    /// <summary>
    /// The default deserializer (non-strict, proposed types checked where reasonable, unless replaced).
    /// Setting it replaces the instance in the current <see cref="JsonHelperService"/>.
    /// </summary>
    public static JsonDeserializer DefaultDeserializer { get => Service<JsonHelperService>.Instance.DefaultDeserializer; set => Service<JsonHelperService>.Instance.DefaultDeserializer = value; }

    /// <summary>
    /// Checks if a text is exactly one valid JSON value (RFC 8259), optionally surrounded by whitespace. Nothing is deserialized.
    /// </summary>
    /// <remarks>
    /// Unlike the <see cref="JsonDeserializer"/>, which accepts some deviations and ignores text behind the first value, this check is
    /// strict. Use it before inserting a text into other JSON. Duplicate field names are not detected.
    /// </remarks>
    /// <param name="text">The text to check.</param>
    /// <returns>True if the text is one valid JSON value; false otherwise, also for null.</returns>
    public static bool IsValidJson(string text) => text != null && new JsonSyntaxChecker(text).IsValid();
}

/// <summary>
/// Service holding the default JSON serializer and deserializer used by <see cref="JsonHelper"/>.
/// </summary>
public class JsonHelperService
{
    JsonSerializer serializer = new(new JsonSerializer.Settings()
    {
        formatting = JsonSerializer.JsonFormatting.Indented
    });
    JsonDeserializer deserializer = new(settings =>
    {
        settings.proposedTypeMode = JsonDeserializer.Settings.ProposedTypeMode.CheckWhereReasonable;
        settings.strict = false;
    });

    /// <summary>
    /// The default serializer. Initially uses <see cref="JsonSerializer.JsonFormatting.Indented"/> formatting.
    /// </summary>
    public JsonSerializer DefaultSerializer { get => serializer; set => serializer = value; }
    /// <summary>
    /// The default deserializer. Initially non-strict and with <see cref="JsonDeserializer.Settings.ProposedTypeMode.CheckWhereReasonable"/>.
    /// </summary>
    public JsonDeserializer DefaultDeserializer { get => deserializer; set => deserializer = value; }
}
