# N&T Update & "What's New" Layout Design Specification

> **Document Type:** UI/UX Specification & Architectural Blueprint  
> **Target Component:** `NT.App` (Desktop Client)  
> **Platforms:** Windows 11 / Windows 10 (x64) | .NET 8 WPF  
> **Design Language:** Fluent 2 Micro-System / N&T Tokenized Geometry  
> **Compliance:** WCAG 2.1 AA/AAA Contrast, Bi-directional RTL/LTR  

---

## 1. Executive Summary & Product Objective

The **Update & "What's New" (Release Notes)** layout bridges the gap between background engine improvements and user awareness. When a user updates N&T (or when a new version is detected), they should instantly understand what changed, why it matters, and how to use new features—without being inundated with raw git commits or technical jargon.

### 1.1 Core Triggers & Scenarios

| Scenario | Trigger Point | Window Title & Mode | Primary CTA |
| :--- | :--- | :--- | :--- |
| **A. Pre-Install (Update Ready)** | Background `UpdateChecker` finds higher release version on GitHub / Cloudflare | `N&T Update Available` (Modeless) | `Update now` (Downloads & runs MSI) |
| **B. Post-Update (First Launch)** | First app launch after version bump (`Settings.LastSeenVersion < CurrentVersion`) | `Welcome to N&T [Version]` (Modal/Modeless) | `Explore New Features` or `Got it` |
| **C. On-Demand Review** | User clicks `Help -> What's New` or `About -> Release Notes` | `What's New in N&T` (CenterOwner Dialog) | `Close` |

---

## 2. Visual Hierarchy & Spatial Geometry

```
┌────────────────────────────────────────────────────────────────────────┐
│  [Icon]  N&T v1.4.6                                    [ v1.4.6 Badge ]│
│          Released November 21, 2026 • 89.1 MB                          │
├────────────────────────────────────────────────────────────────────────┤
│  Smart Filter: [ All (14) ] [ Features (4) ] [ Engine (4) ] [ Fixes (6) ]│
│  (Automatically collapsed if total items <= 4 or single category)      │
│                                                                        │
│  ┌─ Scrollable Feed Container (SurfaceBrush) ───────────────────────┐  │
│  │                                                                   │  │
│  │  ┌─ Hero Feature Banner (Inside ScrollViewer - Auto-collapsible) ┐│  │
│  │  │  [Vector Sparkle Icon]  Batch / Page Link Grabber              ││  │
│  │  │  Right-click any web page to extract all links or media with   ││  │
│  │  │  automatic chunking, cookie forwarding, and 403 prevention.    ││  │
│  │  └────────────────────────────────────────────────────────────────┘│  │
│  │                                                                   │  │
│  │  ┌─ Categorized Changes Cards (CanvasBrush with 1px BorderBrush)─┐│  │
│  │  │  [FEATURE]  Torrent Tracker Force Reannounce & Cooldown Guard  ││  │
│  │  │             Update trackers on demand with smart 30s limits.   ││  │
│  │  └────────────────────────────────────────────────────────────────┘│  │
│  │  ┌────────────────────────────────────────────────────────────────┐│  │
│  │  │  [FEATURE]  YouTube Quality & Audio-Only Selector              ││  │
│  │  │             Download 4K, 1080p, 720p or extract MP3/M4A.       ││  │
│  │  └────────────────────────────────────────────────────────────────┘│  │
│  │  ┌────────────────────────────────────────────────────────────────┐│  │
│  │  │  [ENGINE]   Adaptive HTTP 429 & 503 Backoff                    ││  │
│  │  │             Smart Retry-After parser with exponential fallback.││  │
│  │  └────────────────────────────────────────────────────────────────┘│  │
│  │  ┌────────────────────────────────────────────────────────────────┐│  │
│  │  │  [FIX]      Fixed UI thread synchronization on row recycling.  ││  │
│  │  └────────────────────────────────────────────────────────────────┘│  │
│  └───────────────────────────────────────────────────────────────────┘  │
│                                                                        │
│  [SmoothProgressBar: Optional - 68%]                                   │
│  Status: Downloading update package (62 MB / 89.1 MB)...               │
├────────────────────────────────────────────────────────────────────────┤
│  [View Full Changelog]                    [Remind Later] [Update Now]  │
└────────────────────────────────────────────────────────────────────────┘
```

### 2.1 Spatial Rhythm & Vertical Protection (DPI Scaling)
- **Window Dimensions**: Default `580 × 640 DIP`, MinWidth `500 DIP`, MinHeight `480 DIP`.
- **DPI & Vertical Space Protection**:
  - The `HeroCard` is hosted **inside the ScrollViewer** alongside the list items rather than in a fixed row.
  - On high-DPI laptop displays (125% and 150% scaling with ~600px usable height), placing the hero banner inside the scroll area prevents squashing the feed, allowing natural, unified scrolling.
  - If a release does not define a hero feature (`HasHero == false`), the hero card automatically collapses (`Visibility="Collapsed"`).
- **Outer Margin**: `24 DIP` padding on all sides.
- **Corner Radii**:
  - Main Window: `12 DIP` (matches Windows 11 DWM).
  - Cards: `10 DIP`.
  - Badges & Chips: `6 DIP` to `12 DIP` (Pill style).
  - Action Buttons: `6 DIP` to `8 DIP`.
- **Card Separation**: `10 DIP` vertical gap between release items.

---

## 3. UI/UX Style & Design Token Architecture

All visual elements map strictly to N&T's dynamic theme tokens, guaranteeing instant, seamless recoloring across all **9 official themes** (Light, Dark, System, Midnight, Graphite, Ocean, Forest, Rose, Paper) without restarting the app or risking dispatcher thread affinity issues.

### 3.1 Color & Surface Token Mapping

| UI Element | Resource Token | Light Mode Value | Dark / Charcoal Value |
| :--- | :--- | :--- | :--- |
| **Window Background** | `{DynamicResource CanvasBrush}` | `#F8FAFC` | `#1E1E1E` |
| **Feed Container Fill** | `{DynamicResource SurfaceBrush}` | `#FFFFFF` | `#2D2D30` |
| **Item Card Fill** | `{DynamicResource CanvasBrush}` | `#F8FAFC` | `#1E1E1E` |
| **Card Border** | `{DynamicResource BorderBrush}` | `#E2E8F0` (`Thickness="1"`) | `#38383D` (`Thickness="1"`) |
| **Primary Text** | `{DynamicResource InkBrush}` | `#0F172A` | `#F3F4F6` |
| **Secondary / Subtitles** | `{DynamicResource MutedBrush}` | `#64748B` | `#9CA3AF` |
| **Primary Button Fill** | `{DynamicResource AccentFillBrush}` | Adaptive Accent | Vibrant Accent |
| **Soft Accent / Tints** | `{DynamicResource AccentSoftBrush}` | `12% Accent` | `16% Accent` |

### 3.2 Decoupled Badge Styling (Zero-Brush Data Model Principle)

> [!IMPORTANT]
> **No Brushes in Data Models:** Data models (`ReleaseChangeItem`) must **never** hold WPF `Brush` objects (`BadgeBackground`, `BadgeForeground`). Brushes have UI thread affinity, cannot automatically update on runtime theme changes, and cause cross-thread synchronization exceptions.
>
> All category badge styling is defined in **XAML DataTemplates** using `DataTrigger` rules that point to `{DynamicResource ...}` tokens.

#### Badge Trigger Style Definition:

```xml
<Style x:Key="CategoryBadgeBorderStyle" TargetType="Border">
  <Setter Property="CornerRadius" Value="4"/>
  <Setter Property="Padding" Value="6,2"/>
  <Setter Property="Margin" Value="0,0,10,0"/>
  <Setter Property="VerticalAlignment" Value="Top"/>
  <Setter Property="Background" Value="{DynamicResource AccentSoftBrush}"/>
  <Style.Triggers>
    <DataTrigger Binding="{Binding Category}" Value="Feature">
      <Setter Property="Background" Value="{DynamicResource AccentSoftBrush}"/>
    </DataTrigger>
    <DataTrigger Binding="{Binding Category}" Value="Engine">
      <Setter Property="Background" Value="{DynamicResource InfoSoftBrush}"/>
    </DataTrigger>
    <DataTrigger Binding="{Binding Category}" Value="BugFix">
      <Setter Property="Background" Value="{DynamicResource WarningSoftBrush}"/>
    </DataTrigger>
    <DataTrigger Binding="{Binding Category}" Value="Security">
      <Setter Property="Background" Value="{DynamicResource ErrorSoftBrush}"/>
    </DataTrigger>
    <DataTrigger Binding="{Binding Category}" Value="Update">
      <Setter Property="Background" Value="{DynamicResource SurfaceHoverBrush}"/>
    </DataTrigger>
  </Style.Triggers>
</Style>

<Style x:Key="CategoryBadgeTextStyle" TargetType="TextBlock">
  <Setter Property="FontSize" Value="10.5"/>
  <Setter Property="FontWeight" Value="Bold"/>
  <Setter Property="Foreground" Value="{DynamicResource InkBrush}"/>
  <Style.Triggers>
    <DataTrigger Binding="{Binding Category}" Value="Feature">
      <Setter Property="Foreground" Value="{DynamicResource AccentBrush}"/>
    </DataTrigger>
    <DataTrigger Binding="{Binding Category}" Value="Engine">
      <Setter Property="Foreground" Value="{DynamicResource InfoBrush}"/>
    </DataTrigger>
    <DataTrigger Binding="{Binding Category}" Value="BugFix">
      <Setter Property="Foreground" Value="{DynamicResource WarningBrush}"/>
    </DataTrigger>
    <DataTrigger Binding="{Binding Category}" Value="Security">
      <Setter Property="Foreground" Value="{DynamicResource ErrorBrush}"/>
    </DataTrigger>
    <DataTrigger Binding="{Binding Category}" Value="Update">
      <Setter Property="Foreground" Value="{DynamicResource MutedBrush}"/>
    </DataTrigger>
  </Style.Triggers>
</Style>
```

---

## 4. Smart Filter Bar Logic

To prevent visual clutter on small releases:
1. **Zero-Count Chip Pruning**: Any category chip with a count of `0` is automatically hidden (`Visibility="Collapsed"`).
2. **Threshold Collapse**: If the total count of release items is **4 or less**, or if all items belong to a **single category**, the entire filter bar is hidden (`Visibility="Collapsed"`), freeing vertical space for the content.

---

## 5. Hero Banner & Vector Iconography

In accordance with N&T's architectural guideline (*Section 1.2 "No AI Slop" & Mathematical Vector Precision*):
- The hero banner replaces raw Unicode characters (`★`) with an exact mathematical vector `Path` (Sparkle / Star glyph) drawn on a fixed 24×24 coordinate grid with round stroke caps (`StrokeLineCap="Round"`, `StrokeLineJoin="Round"`).
- Fallback glyph: Uses Segoe Fluent Icons (`&#xE735;` / `&#xE734;`).

---

## 6. Bi-directional (RTL / LTR) & Accessibility (A11y)

- **Native Flow Direction**: Evaluated dynamically via `Ui.DirectionOf(text)`. Arabic descriptions render with correct right-aligned reading flow without reversing dialog action buttons or window chrome.
- **WCAG 2.1 AA/AAA Contrast**: Guaranteed >= `4.5:1` contrast across all 9 official themes.
- **Keyboard Navigation**:
  - `Tab` / `Shift+Tab`: Logical traversal order across action buttons, links, and filter chips.
  - `Enter`: Triggers the default action button (`Update now` or `Got it`).
  - `Esc`: Closes dialog or cancels active update download.

---

## 7. Concrete XAML Blueprint

```xml
<Window x:Class="NT.App.UpdateWindow"
        xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        xmlns:local="clr-namespace:NT.App"
        Style="{StaticResource {x:Type Window}}"
        Title="What's New in N&amp;T"
        Icon="Assets/NT.ico"
        Width="600" Height="660"
        MinWidth="520" MinHeight="500"
        WindowStartupLocation="CenterScreen"
        ShowInTaskbar="True"
        FontSize="13">

  <Window.Resources>
    <!-- Badge Styling via DataTriggers (Separated from Data Model) -->
    <Style x:Key="BadgeBorder" TargetType="Border">
      <Setter Property="CornerRadius" Value="4"/>
      <Setter Property="Padding" Value="6,2"/>
      <Setter Property="Margin" Value="0,0,10,0"/>
      <Setter Property="VerticalAlignment" Value="Top"/>
      <Setter Property="Background" Value="{DynamicResource AccentSoftBrush}"/>
      <Style.Triggers>
        <DataTrigger Binding="{Binding Category}" Value="Feature">
          <Setter Property="Background" Value="{DynamicResource AccentSoftBrush}"/>
        </DataTrigger>
        <DataTrigger Binding="{Binding Category}" Value="Engine">
          <Setter Property="Background" Value="{DynamicResource InfoSoftBrush}"/>
        </DataTrigger>
        <DataTrigger Binding="{Binding Category}" Value="BugFix">
          <Setter Property="Background" Value="{DynamicResource WarningSoftBrush}"/>
        </DataTrigger>
        <DataTrigger Binding="{Binding Category}" Value="Security">
          <Setter Property="Background" Value="{DynamicResource ErrorSoftBrush}"/>
        </DataTrigger>
        <DataTrigger Binding="{Binding Category}" Value="Update">
          <Setter Property="Background" Value="{DynamicResource SurfaceHoverBrush}"/>
        </DataTrigger>
      </Style.Triggers>
    </Style>

    <Style x:Key="BadgeText" TargetType="TextBlock">
      <Setter Property="FontSize" Value="10.5"/>
      <Setter Property="FontWeight" Value="Bold"/>
      <Setter Property="Foreground" Value="{DynamicResource InkBrush}"/>
      <Style.Triggers>
        <DataTrigger Binding="{Binding Category}" Value="Feature">
          <Setter Property="Foreground" Value="{DynamicResource AccentBrush}"/>
        </DataTrigger>
        <DataTrigger Binding="{Binding Category}" Value="Engine">
          <Setter Property="Foreground" Value="{DynamicResource InfoBrush}"/>
        </DataTrigger>
        <DataTrigger Binding="{Binding Category}" Value="BugFix">
          <Setter Property="Foreground" Value="{DynamicResource WarningBrush}"/>
        </DataTrigger>
        <DataTrigger Binding="{Binding Category}" Value="Security">
          <Setter Property="Foreground" Value="{DynamicResource ErrorBrush}"/>
        </DataTrigger>
        <DataTrigger Binding="{Binding Category}" Value="Update">
          <Setter Property="Foreground" Value="{DynamicResource MutedBrush}"/>
        </DataTrigger>
      </Style.Triggers>
    </Style>
  </Window.Resources>

  <Grid Margin="24,20,24,20">
    <Grid.RowDefinitions>
      <!-- Row 0: Header with App Icon and Version Info -->
      <RowDefinition Height="Auto"/>
      <!-- Row 1: Smart Filter Bar (Hidden when <= 4 items) -->
      <RowDefinition Height="Auto"/>
      <!-- Row 2: Scrollable Feed (Contains HeroCard + ChangesList) -->
      <RowDefinition Height="*"/>
      <!-- Row 3: Progress Bar & Status (For Updates) -->
      <RowDefinition Height="Auto"/>
      <!-- Row 4: Action Footer -->
      <RowDefinition Height="Auto"/>
    </Grid.RowDefinitions>

    <!-- 0. Header -->
    <Grid Grid.Row="0" Margin="0,0,0,16">
      <Grid.ColumnDefinitions>
        <ColumnDefinition Width="Auto"/>
        <ColumnDefinition Width="*"/>
      </Grid.ColumnDefinitions>

      <Border Grid.Column="0" Width="52" Height="52" CornerRadius="14"
              Background="{DynamicResource SurfaceBrush}"
              BorderBrush="{DynamicResource BorderBrush}"
              BorderThickness="1" Margin="0,0,16,0" VerticalAlignment="Center">
        <Image Source="Assets/NT.ico" Width="36" Height="36"
               RenderOptions.BitmapScalingMode="HighQuality"
               HorizontalAlignment="Center" VerticalAlignment="Center"/>
      </Border>

      <StackPanel Grid.Column="1" VerticalAlignment="Center">
        <DockPanel LastChildFill="True">
          <Border DockPanel.Dock="Right" Background="{DynamicResource AccentSoftBrush}"
                  CornerRadius="12" Padding="10,4" Margin="8,0,0,0">
            <TextBlock x:Name="VersionBadge" Text="v1.4.6" FontSize="11" FontWeight="Bold"
                       Foreground="{DynamicResource InkBrush}"/>
          </Border>
          <TextBlock x:Name="HeaderTitle" Text="What's New in N&amp;T"
                     Style="{StaticResource DialogHeading}" FontSize="19" FontWeight="SemiBold"/>
        </DockPanel>
        <TextBlock x:Name="HeaderSubtitle" Text="Explore the latest features, performance improvements, and fixes."
                   Style="{StaticResource Muted}" FontSize="12.5" Margin="0,4,0,0"/>
      </StackPanel>
    </Grid>

    <!-- 1. Smart Filter Bar -->
    <StackPanel Grid.Row="1" x:Name="FilterBar" Orientation="Horizontal" Margin="0,0,0,12">
      <RadioButton x:Name="FilterAll" Content="All Updates" IsChecked="True"
                   Style="{StaticResource FilterChipStyle}" Margin="0,0,6,0"/>
      <RadioButton x:Name="FilterFeatures" Content="New Features"
                   Style="{StaticResource FilterChipStyle}" Margin="0,0,6,0"/>
      <RadioButton x:Name="FilterEngine" Content="Engine"
                   Style="{StaticResource FilterChipStyle}" Margin="0,0,6,0"/>
      <RadioButton x:Name="FilterFixes" Content="Fixes"
                   Style="{StaticResource FilterChipStyle}"/>
    </StackPanel>

    <!-- 2. Scrollable Container: Holds HeroCard AND ChangesList -->
    <Border Grid.Row="2" Background="{DynamicResource SurfaceBrush}"
            BorderBrush="{DynamicResource BorderBrush}"
            BorderThickness="1" CornerRadius="10">
      <ScrollViewer x:Name="FeedScroll" VerticalScrollBarVisibility="Auto" HorizontalScrollBarVisibility="Disabled">
        <StackPanel Margin="14,14,14,14">

          <!-- Hero Feature Banner: Inside ScrollViewer for DPI safety -->
          <Border x:Name="HeroCard" Margin="0,0,0,14"
                  Background="{DynamicResource AccentSoftBrush}"
                  BorderBrush="{DynamicResource AccentBrush}"
                  BorderThickness="1" CornerRadius="10" Padding="16,14">
            <Grid>
              <Grid.ColumnDefinitions>
                <ColumnDefinition Width="Auto"/>
                <ColumnDefinition Width="*"/>
              </Grid.ColumnDefinitions>
              <!-- Vector Sparkle Icon (Geometric Primitive) -->
              <Border Grid.Column="0" Width="36" Height="36" CornerRadius="8"
                      Background="{DynamicResource SurfaceBrush}" Margin="0,0,12,0"
                      VerticalAlignment="Top">
                <Viewbox Width="18" Height="18" HorizontalAlignment="Center" VerticalAlignment="Center">
                  <Canvas Width="24" Height="24">
                    <Path Data="M12,2 L14.5,9.5 L22,12 L14.5,14.5 L12,22 L9.5,14.5 L2,12 L9.5,9.5 Z"
                          Fill="{DynamicResource AccentBrush}"/>
                  </Canvas>
                </Viewbox>
              </Border>
              <StackPanel Grid.Column="1">
                <TextBlock x:Name="HeroTitle" Text="Batch &amp; Page Link Grabber" FontWeight="Bold" FontSize="14"
                           Foreground="{DynamicResource InkBrush}"/>
                <TextBlock x:Name="HeroDescription" TextWrapping="Wrap" FontSize="12.5" Margin="0,4,0,0" LineHeight="18"
                           Text="Right-click anywhere on a webpage to grab all links or media with automatic deduplication, chunking, and session cookie forwarding."
                           Foreground="{DynamicResource InkBrush}"/>
              </StackPanel>
            </Grid>
          </Border>

          <!-- Changes List: Clean CanvasBrush cards with 1px BorderBrush -->
          <ItemsControl x:Name="ChangesList">
            <ItemsControl.ItemTemplate>
              <DataTemplate>
                <Border Margin="0,0,0,10" Padding="12,10" CornerRadius="8"
                        Background="{DynamicResource CanvasBrush}"
                        BorderBrush="{DynamicResource BorderBrush}"
                        BorderThickness="1">
                  <DockPanel LastChildFill="True">
                    <Border Style="{StaticResource BadgeBorder}">
                      <TextBlock Text="{Binding CategoryText}" Style="{StaticResource BadgeText}"/>
                    </Border>
                    <StackPanel>
                      <TextBlock Text="{Binding Title}" FontWeight="SemiBold" FontSize="13"
                                 Foreground="{DynamicResource InkBrush}"/>
                      <TextBlock Text="{Binding Description}" TextWrapping="Wrap" FontSize="12"
                                 Margin="0,3,0,0" LineHeight="18"
                                 Foreground="{DynamicResource MutedBrush}"/>
                    </StackPanel>
                  </DockPanel>
                </Border>
              </DataTemplate>
            </ItemsControl.ItemTemplate>
          </ItemsControl>

        </StackPanel>
      </ScrollViewer>
    </Border>

    <!-- 3. Progress & Status Info -->
    <StackPanel Grid.Row="3" Margin="0,12,0,0">
      <ProgressBar x:Name="DownloadBar" Maximum="100" Height="6" Visibility="Collapsed" Margin="0,0,0,4"/>
      <TextBlock x:Name="StatusText" FontSize="12" Style="{StaticResource Muted}"/>
    </StackPanel>

    <!-- 4. Footer Actions -->
    <Grid Grid.Row="4" Margin="0,16,0,0">
      <TextBlock VerticalAlignment="Center">
        <Hyperlink Click="FullChangelog_Click">View full GitHub changelog</Hyperlink>
      </TextBlock>

      <StackPanel Orientation="Horizontal" HorizontalAlignment="Right">
        <Button x:Name="SecondaryButton" Content="Remind me later" Margin="0,0,8,0" MinWidth="110" MinHeight="32"/>
        <Button x:Name="PrimaryButton" Content="Update now" Style="{StaticResource PrimaryButton}" MinWidth="120" MinHeight="32"/>
      </StackPanel>
    </Grid>
  </Grid>
</Window>
```

---

## 8. Data Model & Fallback Changelog Parser

### 8.1 Pure .NET Data Model (Zero WPF UI Dependencies)

```csharp
namespace NT.App;

public enum ChangeCategory
{
    Feature,
    Engine,
    Improvement,
    BugFix,
    Security,
    Update // Fallback category
}

public sealed record ReleaseChangeItem(
    ChangeCategory Category,
    string Title,
    string Description,
    bool IsHero = false)
{
    public string CategoryText => Category switch
    {
        ChangeCategory.Feature => "FEATURE",
        ChangeCategory.Engine => "ENGINE",
        ChangeCategory.Improvement => "IMPROVEMENT",
        ChangeCategory.BugFix => "FIX",
        ChangeCategory.Security => "SECURITY",
        _ => "UPDATE"
    };
}
```

### 8.2 Changelog Parser with Robust Fallback Rule

```csharp
public static class ChangelogParser
{
    public static (ReleaseChangeItem? Hero, List<ReleaseChangeItem> Items) Parse(string? markdown)
    {
        var items = new List<ReleaseChangeItem>();
        if (string.IsNullOrWhiteSpace(markdown)) return (null, items);

        var lines = markdown.Replace("\r", "").Split('\n');
        ChangeCategory currentCat = ChangeCategory.Update;
        bool hasExplicitCategories = false;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            // Detect Category Headings (e.g. "### Features", "### Bug Fixes", "### Engine")
            if (line.StartsWith('#'))
            {
                var h = line.TrimStart('#').Trim();
                if (h.Contains("Feature", StringComparison.OrdinalIgnoreCase)) { currentCat = ChangeCategory.Feature; hasExplicitCategories = true; }
                else if (h.Contains("Engine", StringComparison.OrdinalIgnoreCase) || h.Contains("Core", StringComparison.OrdinalIgnoreCase)) { currentCat = ChangeCategory.Engine; hasExplicitCategories = true; }
                else if (h.Contains("Fix", StringComparison.OrdinalIgnoreCase)) { currentCat = ChangeCategory.BugFix; hasExplicitCategories = true; }
                else if (h.Contains("Security", StringComparison.OrdinalIgnoreCase)) { currentCat = ChangeCategory.Security; hasExplicitCategories = true; }
                else if (h.Contains("Improve", StringComparison.OrdinalIgnoreCase)) { currentCat = ChangeCategory.Improvement; hasExplicitCategories = true; }
                continue;
            }

            // Bullet points
            if (line.StartsWith('-') || line.StartsWith('*'))
            {
                var content = line.TrimStart('-', '*', ' ').Trim();
                var parts = content.Split(new[] { ':', '—', '-' }, 2);
                string title = parts[0].Trim();
                string desc = parts.Length > 1 ? parts[1].Trim() : "";

                items.Add(new ReleaseChangeItem(currentCat, title, desc));
            }
        }

        // Robust Fallback: If text had no headings or bullet points, treat non-empty lines as generic items
        if (items.Count == 0)
        {
            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;
                items.Add(new ReleaseChangeItem(ChangeCategory.Update, line, ""));
            }
        }

        // Identify Hero (First major feature, if any)
        ReleaseChangeItem? hero = items.FirstOrDefault(i => i.Category == ChangeCategory.Feature);
        return (hero, items);
    }
}
```

---

## 9. Verification & Review Checklist

Before implementing this layout in production code, verify:
- [ ] **Data Model Decoupled**: `ReleaseChangeItem` has zero `Brush` references.
- [ ] **Dynamic Theme Safety**: Badges adapt instantaneously when swapping between all 9 themes.
- [ ] **DPI & Vertical Protection**: `HeroCard` is inside `ScrollViewer` and collapses when `Hero == null`.
- [ ] **Smart Filter Collapse**: Filter bar hides when total items <= 4 or single category; 0-count chips hidden.
- [ ] **Accessible Backgrounds**: Cards use `CanvasBrush` + `BorderBrush` on `SurfaceBrush` container (>= 4.5:1 contrast).
- [ ] **Vector Iconography**: Pure XAML Path vector icon used for Hero card without external dependencies.
- [ ] **Parser Fallback Guarantee**: Plain text or heading-less release notes fall back gracefully to `UPDATE` items.
