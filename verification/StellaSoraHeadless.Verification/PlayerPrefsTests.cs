using UnityEngine;
using Xunit;

namespace StellaSoraHeadless.Verification;

public sealed class PlayerPrefsTests
{
    [Fact]
    public void PreferencesUsedByUltimateTimelineCanRoundTrip()
    {
        const string key = "headless-ultimate-test";
        PlayerPrefs.DeleteKey(key);
        Assert.Equal(17, PlayerPrefs.GetInt(key, 17));
        PlayerPrefs.SetInt(key, 2);
        Assert.Equal(2, PlayerPrefs.GetInt(key, 17));
        PlayerPrefs.DeleteKey(key);
        Assert.False(PlayerPrefs.HasKey(key));
    }
}
