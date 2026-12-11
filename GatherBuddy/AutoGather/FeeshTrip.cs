namespace GatherBuddy.AutoGather;

internal sealed class FeeshTrip(uint fishId, ulong characterId)
{
    public uint FishId { get; } = fishId;
    public ulong CharacterId { get; } = characterId;
    public bool Accepted { get; private set; }
    public bool? Completed { get; private set; }
    public bool CancellationRequested { get; private set; }
    public bool StopRequested { get; private set; }
    public bool StopAccepted { get; private set; }

    public void Accept() => Accepted = true;

    public void ObserveCompletion(uint fishId, bool done)
    {
        if (FishId == fishId && !Completed.HasValue)
        {
            Accepted = true;
            Completed = done;
        }
    }

    public bool RequestStop()
    {
        CancellationRequested = true;
        if (!Accepted || Completed.HasValue || StopRequested)
            return false;
        StopRequested = true;
        return true;
    }

    public void AcknowledgeStop(bool accepted) => StopAccepted = accepted;

    public bool CanSettle(bool ready, bool rodOut) => Completed.HasValue && ready && !rodOut;
}
