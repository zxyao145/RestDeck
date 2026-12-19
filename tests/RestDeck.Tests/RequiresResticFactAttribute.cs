using RestDeck.Services;

namespace RestDeck.Tests;

public sealed class RequiresResticFactAttribute : FactAttribute
{
    public RequiresResticFactAttribute()
    {
        if (ResticLocator.Find(null, Environment.GetEnvironmentVariable("PATH")) is null)
            Skip = "restic not installed";
    }
}
