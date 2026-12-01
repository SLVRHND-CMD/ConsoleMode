using ConsoleMode.Models;

namespace ConsoleMode.Services.Interfaces;

public interface IDisplayService
{
    DisplayCapabilities GetPrimaryDisplayCapabilities();
    bool SetRefreshRate(int refreshRateHz);
}
