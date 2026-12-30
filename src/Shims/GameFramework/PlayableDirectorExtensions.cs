using UnityEngine;
using UnityEngine.Playables;

public static class PlayableDirectorExtensions
{
    public static bool SetGenericBinding(this PlayableDirector self, string trackName, Object binding)
        => PlayableDirectorBridge.SetNamedGenericBinding(self, trackName, binding);

    public static void SetPlaySpeed(this PlayableDirector self, double speed)
        => PlayableDirectorBridge.SetPlaySpeed(self, speed);
}
