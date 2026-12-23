namespace Desk;
// Only a reply that still owns the current page revision can reach the window.
public sealed class Revision
{
    public long Current { get; private set; }
    public void Next() => Current++;
    public bool Accept(long pending) => Current == pending;
}
