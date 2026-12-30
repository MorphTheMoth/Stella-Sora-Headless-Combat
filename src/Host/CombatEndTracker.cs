using System;

namespace StellaSoraHeadless.Host;

/// <summary>Observes the game's fight-ending events without changing their dispatch.</summary>
public sealed class CombatEndTracker : IDisposable
{
    private const string PlayerDiedEvent = "ADVENTURE_BATTLE_PLAYER_DIED";
    private const string BattleFinishedEvent = "ADVENTURE_BATTLE_FINISH_MSG";
    private readonly IEventDispatcher _dispatcher;

    public bool PlayerDefeated { get; private set; }
    public bool Finished { get; private set; }

    public CombatEndTracker(IEventDispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        if (!_dispatcher.AddEventListener(PlayerDiedEvent, OnPlayerDied))
            throw new InvalidOperationException("Could not observe the player-death event.");
        if (!_dispatcher.AddEventListener(BattleFinishedEvent, OnBattleFinished))
        {
            _dispatcher.RemoveEventListener(PlayerDiedEvent, OnPlayerDied);
            throw new InvalidOperationException("Could not observe the combat-finished event.");
        }
    }

    private void OnPlayerDied(IEvent _) => PlayerDefeated = true;
    private void OnBattleFinished(IEvent _) => Finished = true;

    public void Dispose()
    {
        _dispatcher.RemoveEventListener(PlayerDiedEvent, OnPlayerDied);
        _dispatcher.RemoveEventListener(BattleFinishedEvent, OnBattleFinished);
    }
}
