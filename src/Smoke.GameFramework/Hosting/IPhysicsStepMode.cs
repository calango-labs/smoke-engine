namespace Smoke.Hosting;

/// <summary>Supplies gameplay work on both sides of a shared physics step.</summary>
public interface IPhysicsStepMode<TFrame, TState> where TFrame : allows ref struct
{
    TState BeforePhysics(in TFrame frame);
    void AfterPhysics(in TFrame frame, TState stepped);
}
