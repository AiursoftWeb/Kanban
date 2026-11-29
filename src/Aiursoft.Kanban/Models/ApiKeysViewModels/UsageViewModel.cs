using System.Diagnostics.CodeAnalysis;
using Aiursoft.Kanban.Entities;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.Kanban.Models.ApiKeysViewModels;

[ExcludeFromCodeCoverage]
public class UsageViewModel : UiStackLayoutViewModel
{
    public UsageViewModel()
    {
        PageTitle = "API Key Usage";
    }

    public required PersonalApiKey Key { get; init; }
    public string? RawKey { get; init; }
    public required string BaseUrl { get; init; }
}
