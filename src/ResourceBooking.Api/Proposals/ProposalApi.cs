using System.Text.Json;
using ResourceBooking.Core.Bookings;
using static BookingHttp;

internal sealed record Decision(string Choice, string Comment, Guid OperatorId, DateTimeOffset DecidedAt);
internal sealed record Proposal(Guid ProposalId, Guid JobId, int Attempt, Advice Advice, Decision? Decision)
{
    public string Status => Decision?.Choice ?? "pending";
}
internal sealed record ReviewState(Booking Job, Proposal? Proposal);

internal interface IProposalStore
{
    Task<ReviewState> Read(Guid jobId, CancellationToken ct);
    Task<Proposal> Publish(Guid jobId, int attempt, Advice advice, CancellationToken ct);
    Task<Proposal> Decide(Proposal proposal, Guid actor, string choice, string comment, CancellationToken ct);
}

internal static class ProposalApi
{
    public static void Map(RouteGroupBuilder api)
    {
        const string route = "/bookings/{bookingId}/proposal";
        api.MapGet(route, Read);
        api.MapPost(route, Analyze);
        api.MapPost(route + "/{proposalId}/decision", Decide);
    }

    static ApiError Missing() => new(404, "proposal_not_found", "Предложение не найдено");

    static async Task<ReviewState> Load(HttpContext c, IProposalStore store, string bookingId)
    {
        var state = await store.Read(Id(bookingId, "bookingId"), c.RequestAborted);
        if (!Manages(c, state.Job.ResourceId)) throw ApiError.Missing();
        if (!state.Job.Status.IsFinal()) throw new ApiError(409, "job_active", "Бронь ещё активна");
        if (state.Proposal != null) c.Items["proposal_id"] = state.Proposal.ProposalId;
        return state;
    }

    static async Task<IResult> Read(HttpContext c, IProposalStore store, string bookingId) =>
        Results.Ok((await Load(c, store, bookingId)).Proposal ?? throw Missing());

    static async Task<IResult> Analyze(HttpContext c, IProposalStore store, IProposalTool tool, string bookingId)
    {
        var state = await Load(c, store, bookingId);
        if ((await Body(c)).Length != 0) throw ApiError.Invalid("body");
        if (state.Proposal != null) return Results.Ok(state.Proposal);

        var input = new AgentContext(state.Job.Status.ToApiCode());
        Advice advice;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var json = await tool.Analyze(input, deadline.Token).WaitAsync(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            advice = ProposalValidator.Validate(json, input);
        }
        catch (ProposalFailure failure)
        {
            c.Items["proposal_error"] = failure.Message switch
            {
                "action" or "reason" or "confidence" or "evidence" => failure.Message,
                _ => "schema"
            };
            throw new ApiError(502, "invalid_proposal", "Совет не прошёл проверку");
        }
        catch (Exception e) when ((e is TimeoutException or OperationCanceledException) &&
                                  !c.RequestAborted.IsCancellationRequested)
        {
            c.Items["proposal_error"] = "timeout";
            throw new ApiError(504, "agent_timeout", "Время анализа истекло");
        }

        var saved = await store.Publish(state.Job.Id, state.Job.CheckAttempt, advice, c.RequestAborted);
        c.Items["proposal_id"] = saved.ProposalId;
        return Results.Ok(saved);
    }

    static async Task<IResult> Decide(HttpContext c, IProposalStore store, string bookingId, string proposalId)
    {
        var proposal = (await Load(c, store, bookingId)).Proposal ?? throw Missing();
        if (proposal.ProposalId != Id(proposalId, "proposalId")) throw Missing();
        if (!c.Request.HasJsonContentType())
            throw new ApiError(415, "unsupported_media_type", "Требуется JSON");
        using var json = JsonDocument.Parse(await Body(c));
        var root = json.RootElement;
        if (!ProposalValidator.Exact(root, "choice", "comment")) throw ApiError.Invalid("body");
        var choice = ProposalValidator.Text(root, "choice");
        var comment = ProposalValidator.Text(root, "comment");
        if (choice is not ("accepted" or "declined")) throw ApiError.Invalid("choice");
        if (string.IsNullOrWhiteSpace(comment) || comment.Length > 500 || comment.Contains('\0'))
            throw ApiError.Invalid("comment");

        var saved = await store.Decide(proposal, User(c), choice, comment, c.RequestAborted);
        if (saved.Decision?.Choice != choice || saved.Decision.Comment != comment)
            throw new ApiError(409, "decision_conflict", "Решение уже принято");
        c.Items["proposal_choice"] = saved.Decision.Choice;
        return Results.Ok(saved);
    }
}
