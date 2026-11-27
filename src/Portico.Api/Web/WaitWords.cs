// How long to wait, said the way a person says it: seconds under a minute, whole minutes (rounded up) above.
namespace Portico.Api.Web;

public static class WaitWords
{
    public static string For(int seconds)
    {
        if (seconds < 60)
        {
            var s = Math.Max(1, seconds);
            return s == 1 ? "1 second" : $"{s} seconds";
        }
        var minutes = (int)Math.Ceiling(seconds / 60.0);
        return minutes == 1 ? "1 minute" : $"{minutes} minutes";
    }
}
