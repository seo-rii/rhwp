namespace Rhwp.WinUI;

internal sealed class ChatScrollState
{
    private const double Tolerance = 1;
    private double previousExtent;
    public bool FollowsEnd { get; private set; } = true;
    public double LastOffset { get; private set; }

    internal void PauseFollowing() => FollowsEnd = false;

    public void Observe(double offset, double extent)
    {
        if (extent - offset <= Tolerance)
            FollowsEnd = true;
        else if (offset + Tolerance < LastOffset && extent >= previousExtent - Tolerance)
            FollowsEnd = false;
        LastOffset = offset;
        previousExtent = extent;
    }

    public void Reset()
    {
        FollowsEnd = true;
        LastOffset = previousExtent = 0;
    }
}
