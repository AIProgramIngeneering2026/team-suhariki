using System.Text.Json;

internal sealed record AgentContext(string Status);
internal sealed record Fact(string Field, string Value);
internal sealed record Advice(string Action, string Reason, Fact[] Evidence, double Confidence);

internal interface IProposalTool
{
    Task<string> Analyze(AgentContext input, CancellationToken ct);
}

internal sealed class MockProposalTool : IProposalTool
{
    public Task<string> Analyze(AgentContext input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (action, reason) = input.Status switch
        {
            "used" => ("verify_usage", "Бронь использована. Сверьте отметку с журналом помещения."),
            "rejected" => ("review_slot", "Заявка отклонена. Обсудите другой интервал."),
            _ => ("review_history", "Бронь завершена без использования. Проверьте историю переходов.")
        };
        return Task.FromResult(JsonSerializer.Serialize(new
        {
            action, reason, evidence = new[] { new { field = "status", value = input.Status } },
            confidence = 1
        }));
    }
}

internal sealed class ProposalFailure(string code) : Exception(code);

internal static class ProposalValidator
{
    // Count names as well as checking membership to reject duplicate JSON keys.
    public static bool Exact(JsonElement element, params string[] names) =>
        element.ValueKind == JsonValueKind.Object &&
        element.EnumerateObject().Count() == names.Length &&
        names.All(n => element.TryGetProperty(n, out _));

    public static string? Text(JsonElement obj, string name) =>
        obj.GetProperty(name).ValueKind == JsonValueKind.String ? obj.GetProperty(name).GetString() : null;

    public static Advice Validate(string json, AgentContext input)
    {
        if (string.IsNullOrEmpty(json) || json.Length > 16384) throw new ProposalFailure("schema");
        try
        {
            using var doc = JsonDocument.Parse(json);
            var obj = doc.RootElement;
            if (!Exact(obj, "action", "reason", "evidence", "confidence"))
                throw new ProposalFailure("schema");

            var action = Text(obj, "action");
            if ((input.Status, action) is not (("used", "verify_usage") or ("rejected", "review_slot")
                or ("expired" or "check_failed" or "timed_out" or "cancelled", "review_history")))
                throw new ProposalFailure("action");

            var reason = Text(obj, "reason");
            if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500 || reason.Contains('\0'))
                throw new ProposalFailure("reason");
            var number = obj.GetProperty("confidence");
            if (number.ValueKind != JsonValueKind.Number || !number.TryGetDouble(out var confidence)
                || !double.IsFinite(confidence) || confidence is < 0 or > 1)
                throw new ProposalFailure("confidence");

            var facts = obj.GetProperty("evidence");
            if (facts.ValueKind != JsonValueKind.Array || facts.GetArrayLength() is < 1 or > 8)
                throw new ProposalFailure("evidence");
            var verified = new List<Fact>();
            foreach (var fact in facts.EnumerateArray())
            {
                if (!Exact(fact, "field", "value") || Text(fact, "field") != "status" ||
                    Text(fact, "value") != input.Status)
                    throw new ProposalFailure("evidence");
                verified.Add(new Fact("status", input.Status));
            }
            return new Advice(action!, reason, verified.ToArray(), confidence);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new ProposalFailure("schema");
        }
    }
}
