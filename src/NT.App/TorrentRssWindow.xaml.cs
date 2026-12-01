using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using NT.Core;
using NT.Torrent;

namespace NT.App;

public sealed record RssFeedRow(RssFeedSubscription Feed)
{
    public string Id => Feed.Id;
    public string Name => Feed.Name;
    public string StatusSummary => !string.IsNullOrWhiteSpace(Feed.LastError)
        ? "Error"
        : Feed.LastCheckedUtc.HasValue
            ? $"OK ({Feed.LastCheckedUtc.Value.ToLocalTime():HH:mm})"
            : "Not checked";
}

public sealed record RssItemRow(RssFeedItem Item)
{
    public string Title => Item.Title;
    public string DownloadUrl => Item.DownloadUrl;
    public string SizeText => Item.SizeBytes is > 0 ? DownloadRow.FormatBytes(Item.SizeBytes.Value) : "—";
    public string StateText => Item.AlreadySeen ? "Seen" : Item.IsMagnet ? "Magnet" : "Torrent";
}

public partial class TorrentRssWindow : Window
{
    private readonly TorrentRssService _rss;
    private readonly Func<ProxyOptions?>? _getProxy;
    private readonly Func<string, bool, Task>? _enqueueAsync;
    private readonly bool _allowLoopback;
    private readonly ObservableCollection<RssFeedRow> _feeds = [];
    private readonly ObservableCollection<RssRule> _rules = [];
    private readonly ObservableCollection<RssItemRow> _items = [];

    public TorrentRssWindow(
        TorrentRssService rss,
        Func<ProxyOptions?>? getProxy = null,
        Func<string, bool, Task>? enqueueAsync = null,
        bool allowLoopbackForTesting = false)
    {
        _rss = rss;
        _getProxy = getProxy;
        _enqueueAsync = enqueueAsync;
        _allowLoopback = allowLoopbackForTesting;
        InitializeComponent();

        FeedList.ItemsSource = _feeds;
        RuleList.ItemsSource = _rules;
        ItemList.ItemsSource = _items;
        ReloadLists();
    }

    private void ReloadLists()
    {
        var selectedId = (FeedList.SelectedItem as RssFeedRow)?.Id;
        _feeds.Clear();
        foreach (var f in _rss.Feeds) _feeds.Add(new RssFeedRow(f));
        if (selectedId is not null) FeedList.SelectedItem = _feeds.FirstOrDefault(f => f.Id == selectedId);
        if (FeedList.SelectedItem is null && _feeds.Count > 0) FeedList.SelectedIndex = 0;

        _rules.Clear();
        foreach (var r in _rss.Rules) _rules.Add(r);
    }

    private void FeedList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FeedList.SelectedItem is RssFeedRow row && !string.IsNullOrEmpty(row.Feed.LastError))
            StatusText.Text = row.Feed.LastError;
    }

    private void AddFeed_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var created = _rss.AddOrUpdateFeed(new RssFeedSubscription { Name = FeedNameBox.Text, Url = FeedUrlBox.Text });
            FeedNameBox.Clear();
            FeedUrlBox.Clear();
            ReloadLists();
            FeedList.SelectedItem = _feeds.FirstOrDefault(f => f.Id == created.Id);
            StatusText.Text = $"Added feed '{created.Name}'.";
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private void RemoveFeed_Click(object sender, RoutedEventArgs e)
    {
        if (FeedList.SelectedItem is not RssFeedRow row) return;
        _rss.RemoveFeed(row.Id);
        ReloadLists();
        _items.Clear();
        StatusText.Text = $"Removed feed '{row.Name}'.";
    }

    private void AddRule_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var feedId = (FeedList.SelectedItem as RssFeedRow)?.Id;
            var rule = _rss.AddOrUpdateRule(new RssRule
            {
                Name = RuleNameBox.Text,
                FeedId = feedId,
                IncludeRegex = IncludeRegexBox.Text.Trim(),
                ExcludeRegex = ExcludeRegexBox.Text.Trim()
            });
            RuleNameBox.Clear();
            IncludeRegexBox.Clear();
            ExcludeRegexBox.Clear();
            ReloadLists();
            StatusText.Text = $"Saved rule '{rule.Name}'.";
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private async void CheckFeed_Click(object sender, RoutedEventArgs e)
    {
        if (FeedList.SelectedItem is not RssFeedRow row)
        {
            StatusText.Text = "Select an RSS feed first.";
            return;
        }
        CheckAllButton.IsEnabled = false;
        StatusText.Text = $"Checking {row.Name}…";
        try
        {
            var res = await _rss.PollFeedAsync(row.Id, _getProxy?.Invoke(), allowLoopbackForTesting: _allowLoopback);
            _items.Clear();
            foreach (var item in res.Items) _items.Add(new RssItemRow(item));

            int autoAdded = 0;
            if (_enqueueAsync is not null)
            {
                foreach (var (item, rule) in res.MatchedForAutoAdd)
                {
                    try { await _enqueueAsync(item.DownloadUrl, rule.AddPaused); autoAdded++; }
                    catch (Exception ex) { ErrorHandler.Record("RssAutoAdd", ex); }
                }
            }
            ReloadLists();
            StatusText.Text = res.Error is not null
                ? "Feed error: " + res.Error
                : $"Fetched {res.Items.Count} item(s); auto-matched {res.MatchedForAutoAdd.Count} (queued {autoAdded}).";
        }
        catch (Exception ex)
        {
            ErrorHandler.Record("RssCheckFeed", ex);
            StatusText.Text = "Check failed: " + ex.Message;
        }
        finally
        {
            CheckAllButton.IsEnabled = true;
        }
    }

    private async void DownloadSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = ItemList.SelectedItems.OfType<RssItemRow>().ToList();
        if (selected.Count == 0 && ItemList.SelectedItem is RssItemRow single) selected.Add(single);
        if (selected.Count == 0 || _enqueueAsync is null) return;

        int count = 0;
        foreach (var row in selected)
        {
            try { await _enqueueAsync(row.DownloadUrl, false); count++; }
            catch (Exception ex) { ErrorHandler.Record("RssDownloadSelected", ex); }
        }
        StatusText.Text = $"Queued {count} item(s).";
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
