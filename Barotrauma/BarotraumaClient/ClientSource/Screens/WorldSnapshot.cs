namespace Barotrauma;

// Use value data captured by the owning thread. The stamp holds world identities
// for validation only; readers must never dereference them to fill in missing data.
internal readonly record struct WorldSnapshot<T>(GameMain.WorldStamp World, T Value) where T : struct
{
    internal T ReadCurrent() => World.IsCurrent ? Value : default;
}
