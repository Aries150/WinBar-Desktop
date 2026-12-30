using System;
using System.Collections.Generic;
using System.Text.Json;

namespace WinBar;

internal sealed partial class CodexActivity
{
    // Desktop's asynchronous question tool returns immediately. Its tool output
    // means "shown", not "answered". Only the matching structured user reply,
    // a turn boundary or a terminal event can retire that question.
    private static Event ParseMessage(ref Utf8JsonReader r, DateTimeOffset at)
    {
        bool question = r.ValueTextEquals("AgentMessage"u8);
        string? id = null;
        bool asyncDelivery = false, hasQuestions = false, content = false;
        while (r.Read())
        {
            if (r.TokenType == JsonTokenType.EndObject && r.CurrentDepth == 2) break;
            if (r.TokenType == JsonTokenType.EndArray && r.CurrentDepth == 3) content = false;
            if (r.TokenType != JsonTokenType.PropertyName) continue;
            if (r.CurrentDepth == 3)
            {
                if (question && r.ValueTextEquals("id"u8)) id = ReadIdentifier(ref r);
                else if (question && r.ValueTextEquals("delivery"u8))
                    asyncDelivery = r.Read() && r.TokenType == JsonTokenType.String && r.ValueTextEquals("async"u8);
                else if (question && r.ValueTextEquals("questions"u8))
                    hasQuestions = r.Read() && r.TokenType == JsonTokenType.StartArray && r.Read() &&
                        r.TokenType == JsonTokenType.StartObject;
                else if (!question && r.ValueTextEquals("content"u8))
                    content = r.Read() && r.TokenType == JsonTokenType.StartArray;
                if (hasQuestions && asyncDelivery && id != null) return new(at, Signal.Ask, Call: id);
            }
            else if (content && r.CurrentDepth == 5 && r.ValueTextEquals("text"u8) &&
                r.Read() && r.TokenType == JsonTokenType.String &&
                (r.ValueSpan.StartsWith("<send_user_message_question_reply>"u8) ||
                 r.ValueSpan.StartsWith("\\u003Csend_user_message_question_reply"u8)))
            {
                if (AnswerIds(r.GetString()!) is { Length: > 0 } ids) return new(at, Signal.Answer, Answers: ids);
            }
        }
        return default;
    }

    private static string[] AnswerIds(string text)
    {
        const string open = "<send_user_message_question_reply>", close = "</send_user_message_question_reply>";
        if (!text.StartsWith(open, StringComparison.Ordinal) || !text.TrimEnd().EndsWith(close, StringComparison.Ordinal)) return [];
        using var answers = JsonDocument.Parse(text[open.Length..text.LastIndexOf(close, StringComparison.Ordinal)]);
        if (answers.RootElement.ValueKind != JsonValueKind.Array) return [];
        var ids = new HashSet<string>();
        foreach (var answer in answers.RootElement.EnumerateArray())
        {
            if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("questionItemId", out var value) ||
                value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: <= 512 } key) continue;
            using var doc = JsonDocument.Parse(key);
            var item = doc.RootElement;
            if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() >= 2 &&
                item[0].ValueKind == JsonValueKind.String && item[0].ValueEquals("request_user_input_async") &&
                item[1].ValueKind == JsonValueKind.String && item[1].GetString() is { Length: > 0 and <= 160 } id) ids.Add(id);
        }
        return [.. ids];
    }

    private static string? ReadIdentifier(ref Utf8JsonReader r) =>
        r.Read() && r.TokenType == JsonTokenType.String && r.ValueSpan.Length is > 0 and <= 160 ? r.GetString() : null;

    // The synchronous form does wait for a matching tool result. Ignore arguments,
    // output, nested examples and every other tool, including the async form.
    private static Event ParseRequest(ReadOnlySpan<byte> line)
    {
        if (line.IndexOf("\"request_user_input\""u8) < 0 && line.IndexOf("\"function_call_output\""u8) < 0) return default;
        var r = new Utf8JsonReader(line, isFinalBlock: false, state: default);
        DateTimeOffset at = default;
        string? id = null;
        bool envelope = false, payload = false, request = false, output = false, named = false;
        try
        {
            while (r.Read())
            {
                if (r.TokenType == JsonTokenType.EndObject && r.CurrentDepth == 1) payload = false;
                if (r.TokenType != JsonTokenType.PropertyName) continue;
                if (r.CurrentDepth == 1)
                {
                    if (r.ValueTextEquals("timestamp"u8))
                    {
                        if (!r.Read() || r.TokenType != JsonTokenType.String || !r.TryGetDateTimeOffset(out at)) return default;
                    }
                    else if (r.ValueTextEquals("type"u8))
                        envelope = r.Read() && r.TokenType == JsonTokenType.String && r.ValueTextEquals("response_item"u8);
                    else if (r.ValueTextEquals("payload"u8))
                        payload = r.Read() && r.TokenType == JsonTokenType.StartObject;
                }
                else if (payload && r.CurrentDepth == 2)
                {
                    if (r.ValueTextEquals("type"u8))
                    {
                        if (!r.Read() || r.TokenType != JsonTokenType.String) return default;
                        request = r.ValueTextEquals("function_call"u8);
                        output = r.ValueTextEquals("function_call_output"u8);
                        if (!request && !output) return default;
                    }
                    else if (r.ValueTextEquals("name"u8))
                        named = r.Read() && r.TokenType == JsonTokenType.String && r.ValueTextEquals("request_user_input"u8);
                    else if (r.ValueTextEquals("call_id"u8)) id = ReadIdentifier(ref r);
                }
                if (at != default && envelope && id != null && (request && named || output))
                    return new(at, output ? Signal.Resolve : Signal.Request, Call: id);
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { }
        return default;
    }
}
