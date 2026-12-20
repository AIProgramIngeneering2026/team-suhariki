using System.Text.Json;

internal sealed class PostgresProposals(Database db) : IProposalStore
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    static async Task<Proposal?> Find(Session s, Guid jobId, int attempt)
    {
        var row = await s.Scalar("""
            select json_build_object(
                'proposalId',id,'jobId',booking_id,'attempt',attempt,'advice',advice,
                'decision',case when choice is not null then json_build_object(
                    'choice',choice,'comment',comment,'operatorId',operator_id,'decidedAt',decided_at)
                end)::text
            from booking_proposals where booking_id=$1 and attempt=$2
            """, jobId, attempt);
        if (row is not string data) return null;
        var proposal = JsonSerializer.Deserialize<Proposal>(data, Json)!;
        if (proposal.Decision is not { } decision) return proposal;
        return proposal with
        {
            Decision = decision with { DecidedAt = decision.DecidedAt.ToOffset(TimeSpan.FromHours(5)) }
        };
    }

    public Task<ReviewState> Read(Guid jobId, CancellationToken ct) => db.Run(async s =>
    {
        var job = await s.GetAsync(jobId, ct);
        return new ReviewState(job, await Find(s, job.Id, job.CheckAttempt));
    }, ct);

    public Task<Proposal> Publish(Guid jobId, int attempt, Advice advice, CancellationToken ct) =>
        db.Run(async s =>
        {
            // Terminal attempts are immutable. If two analyses raced, read the first saved answer.
            await s.Execute("""
                insert into booking_proposals(booking_id,attempt,advice) values ($1,$2,$3::jsonb)
                on conflict (booking_id,attempt) do nothing
                """, jobId, attempt, JsonSerializer.Serialize(advice, Json));
            return await Find(s, jobId, attempt) ?? throw new InvalidOperationException();
        }, ct);

    public Task<Proposal> Decide(Proposal proposal, Guid actor, string choice, string comment, CancellationToken ct) =>
        db.Run(async s =>
        {
            await s.Execute("""
                update booking_proposals
                set choice=$2, comment=$3, operator_id=$4, decided_at=clock_timestamp()
                where id=$1 and choice is null
                """, proposal.ProposalId, choice, comment, actor);
            return await Find(s, proposal.JobId, proposal.Attempt) ?? throw new InvalidOperationException();
        }, ct);
}
