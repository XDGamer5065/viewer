using System.Collections.Generic;
using System.Threading;
using Viewer.Services;

namespace Viewer.Models;

public sealed class ViewerTab
{
    public List<string> History { get; } = [];
    public int HistoryIndex { get; set; } = -1;
    public string Address { get; set; } = "viewer://newtab";
    public string Message { get; set; } = "Placeholder";
    public string? Status { get; set; }
    public bool StatusIsError { get; set; }
    public CancellationTokenSource? NavigationCancellation { get; set; }
    public MediaPlaybackSession? MediaSession { get; set; }
}
