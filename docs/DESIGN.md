# N&T (NeoDM) Design Specification & Technical Architecture

> **Complete Visual Design System, Functional Logic, and Implementation Guide**  
> Target Platforms: Windows 11 / Windows 10 (x64) | Framework: .NET 8 WPF | Extension: Chromium MV3  
> License: MIT | Identity: N&T (NeoDM)

---

## Table of Contents
1. [Executive Design Philosophy & Core Principles](#1-executive-design-philosophy--core-principles)
2. [Color Architecture & The 9 Official Themes](#2-color-architecture--the-9-official-themes)
3. [Typography, Spatial Geometry & Accessibility](#3-typography-spatial-geometry--accessibility)
4. [Iconography & The 36px / 2.8px Adaptive Toolbar System](#4-iconography--the-36px--28px-adaptive-toolbar-system)
5. [Main Window Workspace Architecture & Data Flow](#5-main-window-workspace-architecture--data-flow)
6. [Dialogs & Modeless Windows: UI & Functional Logic](#6-dialogs--modeless-windows-ui--functional-logic)
7. [Core Download Engine Mechanics, Media & BitTorrent](#7-core-download-engine-mechanics-media--bittorrent)
8. [Native Messaging Bridge & IPC Protocol](#8-native-messaging-bridge--ipc-protocol)
9. [Chromium MV3 Extension UI & Sniffer Specification](#9-chromium-mv3-extension-ui--sniffer-specification)
10. [State Persistence, Recovery & Process Isolation](#10-state-persistence-recovery--process-isolation)
11. [Verification Suites & Build Quality Gates](#11-verification-suites--build-quality-gates)

---

## 1. Executive Design Philosophy & Core Principles

### 1.1 The Workspace Mental Model
N&T is structured around a single foundational premise: **The queue is the workspace, not a marketing dashboard.**
- **Zero Decorative Fluff**: There are no artificial hero banners, promotional carousels, synthetic analytics, or mock demo jobs. Every pixel directly serves real download operations.
- **Proximity of Action**: High-frequency operational controls (Add URL, Add Torrent, Resume, Stop, Delete, Scheduler, Queue Controls) are located immediately adjacent to real-time transfer telemetry.
- **Modeless Non-Blocking Windows**: Detailed progress viewers and download completion notifications operate modelessly without seizing keyboard focus or freezing queue orchestration.

### 1.2 "No AI Slop" & Mathematical Vector Precision
All iconography, layout boundaries, and controls are constructed with rigorous geometric precision:
- **Zero Generative Distortion**: No blurry raster bitmaps, irregular bezier fluctuations, or AI-generated visual clutter.
- **Pure Geometric Primitives**: All vector glyphs are defined mathematically in XAML and SVG on a fixed `32×32` coordinate grid with uniform stroke thicknesses, cleanly closed dual-arc circles, and round caps (`StrokeLineCap="Round"`, `StrokeLineJoin="Round"`).
- **DPI-Agnostic Infinite Scalability**: Rendered natively via WPF `<Viewbox>` + `<Canvas>` + `<Path>` geometries, guaranteeing pixel-perfect sharpness and consistent optical weight across 100%, 125%, 150%, 175%, and 200% display scaling factors.

### 1.3 Windows 11 Native Integration, Naming & Accessibility
- **Fluent 2 Principles**: Subtle control borders, smooth corner radii (6–8 DIP for inputs/buttons, 8–12 DIP for cards/windows), and native window borders that seamlessly integrate with Windows Snap layouts.
- **WCAG 2.1 AA Compliance**: All typography and actionable controls enforce a minimum contrast ratio of **4.5:1** across all 9 official themes.
- **Bidirectional Inclusivity (RTL / LTR)**: Layout dynamically evaluates text (e.g., release notes, filenames, and changelogs) via `Ui.DirectionOf` to render right-to-left scripts (Arabic/Hebrew) natively without layout corruption.
- **Unified Identifier Prefix**: Technical identifiers across binaries, IPC pipes, CSS animations, and environment variables consistently use the `NT` / `nt-` prefix (`NT.App`, `NT.NativeHost`, `NT.Downloads`, `NT_STATE_DIR`, `nt-pulse`).

---

## 2. Color Architecture & The 9 Official Themes

N&T features a tokenized dynamic resource architecture. Swapping themes replaces the active resource dictionary at runtime, repainting all open windows instantly without requiring a process restart.

### 2.1 Dynamic Resource Token Dictionary

| Resource Key | Type | Semantic Role | Light Mode Value | Dark / Charcoal Value |
| :--- | :--- | :--- | :--- | :--- |
| `CanvasBrush` | `SolidColorBrush` | Base window background | `#F8FAFC` | `#1E1E1E` |
| `SidebarBrush` | `SolidColorBrush` | Navigation rail / sidebar surface | `#F1F5F9` | `#252526` |
| `SurfaceBrush` | `SolidColorBrush` | Cards, dialog backdrops, inputs | `#FFFFFF` | `#2D2D30` |
| `SurfaceHoverBrush` | `SolidColorBrush` | Hover state for buttons / rows | `rgba(0,0,0,0.06)` | `rgba(255,255,255,0.08)` |
| `SurfacePressedBrush`| `SolidColorBrush` | Active pressed state for buttons | `rgba(0,0,0,0.12)` | `rgba(255,255,255,0.14)` |
| `BorderBrush` | `SolidColorBrush` | Subtle grid splitters & card outlines | `#E2E8F0` | `#38383D` |
| `ControlBorderBrush`| `SolidColorBrush` | Input field borders & buttons | `#CBD5E1` | `#444448` |
| `InkBrush` | `SolidColorBrush` | Primary high-contrast typography | `#0F172A` | `#F3F4F6` |
| `MutedBrush` | `SolidColorBrush` | Secondary subtitles, timestamps, ETAs | `#64748B` | `#9CA3AF` |
| `DisabledInkBrush` | `SolidColorBrush` | Disabled controls (35% opacity) | `#94A3B8` | `#6B7280` |
| `AccentBrush` | `SolidColorBrush` | Focus outlines, active highlights | Theme Accent | Vibrant Theme Accent |
| `AccentFillBrush` | `Brush` | Primary action buttons (`IsDefault`) | Solid or Gradient | Solid or Gradient |
| `AccentSoftBrush` | `SolidColorBrush` | Subtle badge and selection tints | 12% Accent Opacity | 16% Accent Opacity |
| `SuccessBrush` | `SolidColorBrush` | Completed status, verified hashes | `#10B981` | `#34D399` |
| `WarningBrush` | `SolidColorBrush` | Scheduled tasks, duplicate warnings | `#F59E0B` | `#FBBF24` |
| `ErrorBrush` | `SolidColorBrush` | Failed downloads, validation errors | `#EF4444` | `#F87171` |
| `InfoBrush` | `SolidColorBrush` | Queued state, ambient notifications | `#0EA5E9` | `#38BDF8` |

---

### 2.2 Mathematical Contrast & Accent Adaptation Formula

In `src/NT.App/Theming.cs`, N&T programmatically derives accessible accent colors to guarantee WCAG 4.5:1 compliance for both built-in and user-customized accents:

```csharp
// From src/NT.App/Theming.cs
public static class ThemeManager
{
    private static double Channel(byte c)
    {
        double s = c / 255.0;
        return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    public static double Luminance(Color c) =>
        0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);

    public static double Contrast(Color a, Color b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static Color Mix(Color a, Color b, double t) =>
        Color.FromRgb(
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));

    // Nudges custom accents in 40 fine steps toward white or black until contrast >= 4.5:1
    public static Color EnsureContrast(Color candidate, Color surface, double minRatio = 4.5)
    {
        if (Contrast(candidate, surface) >= minRatio) return candidate;
        bool lighten = Luminance(surface) < 0.5;
        Color target = lighten ? Colors.White : Colors.Black;
        for (int i = 1; i <= 40; i++)
        {
            var mixed = Mix(candidate, target, i / 40.0);
            if (Contrast(mixed, surface) >= minRatio) return mixed;
        }
        return target;
    }
}
```

---

### 2.3 The 9 Concrete Themes Palette Matrix

Every built-in theme's primary `AccentBrush` is pre-verified to satisfy WCAG 2.1 AA (`>= 4.5:1`) against its corresponding `CanvasBrush` and `SurfaceBrush` without requiring runtime distortion:

1. **Light**: Clean enterprise daylight palette (`CanvasBrush`: `#F8FAFC`, `SidebarBrush`: `#F1F5F9`, `AccentBrush`: `#0F766E`).
2. **Dark**: Professional graphite dark palette (`CanvasBrush`: `#1E1E1E`, `SidebarBrush`: `#252526`, `AccentBrush`: `#38BDF8`).
3. **System**: Dynamic bridge that tracks Windows Light/Dark personalization settings at runtime.
4. **Midnight**: Deep OLED cosmic blue (`CanvasBrush`: `#0F141C`, `SidebarBrush`: `#161E2E`, `AccentBrush`: `#818CF8`).
5. **Graphite**: Titanium industrial monochrome (`CanvasBrush`: `#202023`, `SidebarBrush`: `#28282D`, `AccentBrush`: `#A1A1AA`).
6. **Ocean**: Rich deep-sea teal (`CanvasBrush`: `#112533`, `SidebarBrush`: `#173447`, `AccentBrush`: `#2DD4BF`).
7. **Forest**: Emerald organic foliage (`CanvasBrush`: `#132B20`, `SidebarBrush`: `#1A3B2C`, `AccentBrush`: `#34D399`).
8. **Rose**: Subtle burgundy slate (`CanvasBrush`: `#2C1720`, `SidebarBrush`: `#3D202D`, `AccentBrush`: `#FB7185`).
9. **Paper**: Natural warm book-stock parchment (`CanvasBrush`: `#F7F2EA`, `SidebarBrush`: `#EFE8DA`, `AccentBrush`: `#6D28D9`, `InkBrush`: `#382F24`).

---

## 3. Typography, Spatial Geometry & Accessibility

### 3.1 Type Scale Specification
The application utilizes `Segoe UI Variable` (Windows 11) with fallback to `Segoe UI` (Windows 10) and `Cairo` for Arabic text:

- **Window Heading**: `20 DIP`, SemiBold (`FontWeight="600"`), LineHeight `26 DIP`.
- **Dialog Heading**: `18 DIP`, SemiBold (`FontWeight="600"`), LineHeight `24 DIP`.
- **Section Heading**: `14 DIP`, SemiBold (`FontWeight="600"`), LineHeight `20 DIP`.
- **Primary Body / Queue Rows**: `13 DIP`, Regular / Medium, LineHeight `18 DIP`.
- **Toolbar Command Labels**: `11.5 DIP`, Medium (`FontWeight="500"`), TextAlignment `Center`, non-truncated.
- **Secondary / Telemetry**: `11.5–12 DIP`, Regular (`FontWeight="400"`), LineHeight `16 DIP`.
- **Badge / Counter Tokens**: `10.5–11 DIP`, Bold (`FontWeight="700"`), LineHeight `14 DIP`.

### 3.2 Spatial Metrics & Corner Radii Tokens
- **Grid Increment**: Strict 4 DIP base grid (`4`, `8`, `12`, `16`, `20`, `24`, `32`).
- **Corner Radii Tokens**:
  - `ControlRadius`: `6 DIP` (Buttons, TextBoxes, Progress Bars).
  - `CardRadius`: `8–10 DIP` (Dialog containers, Duplicate Alert cards).
  - `PillRadius`: `999 DIP` (Status rail counter badges, category tags).
- **Window Size Bounds**:
  - Main Window: Default `1180 × 720 DIP`, Minimum `900 × 480 DIP`.
  - Add Download Window: Default `580 × 490 DIP`, Minimum `520 × 420 DIP` (tuned height prevents vertical scrollbars when "Save to" expands).
  - Torrent Add Window: Default `680 × 640 DIP`, Minimum `560 × 520 DIP`.
  - Progress Viewer: Default `560 × 460 DIP`, Minimum `480 × 380 DIP`.
  - Settings Window: Default `660 × 620 DIP`, Minimum `580 × 500 DIP`.

---

## 4. Iconography & The 36px / 2.8px Adaptive Toolbar System

The primary application toolbar is built with a mathematically precise, quiet monochrome design inspired by classic power-user download utilities, rendered natively in modern WPF vector geometry with zero legacy bloat or truncated labels.

```
┌──────────────────────────────────────────────────────────────────────────────────────────────────────────┐
│  [+]    (↓)    (■)    (✋)    (🗑)     (🗑✓)   │   (⚙)      (⏰)    │   [🗂↓▾]    [🗂■▾]   │   (🌐)     (🧲)   │
│Add URL Resume  Stop  Stop All Delete Clear Done│ Options  Scheduler │ Start Q   Stop Q   │ Grabber  Torrent  │
└──────────────────────────────────────────────────────────────────────────────────────────────────────────┘
```

### 4.1 Toolbar Design Principles
1. **Normalized 32×32 Coordinate Grid Scaled to 36px**: Every glyph is authored inside a strict `32×32` logical canvas and scaled uniformly via a `36×36` `<Viewbox>`. Unlike direct `Stretch="Uniform"` on a `<Path>`, this preserves identical optical stroke thickness (`2.8px` in logical grid units) and prevents wide or tall icons from visually shrinking.
2. **Seam-Free Closed Geometry**: All circular primitives use symmetrical dual 180-degree arcs (`A r,r 0 1 0 ... A r,r 0 1 0 ... Z`) rather than open-arc approximations, eliminating cap overlap artifacts under thick strokes.
3. **Quiet Monochrome (`{DynamicResource InkBrush}`)**: Glyphs and text inherit the active theme's ink color directly without noisy colored badge backdrops.
4. **Theme-Adaptive Canvas (`{DynamicResource CanvasBrush}`)**: The toolbar container border seamlessly blends with whichever theme canvas is selected (`#F7F2EA` in Paper, `#1E1E1E` in Dark, `#0F141C` in Midnight, etc.).
5. **Actionable Labels Without Truncation**: Every toolbar button uses concise, complete terminology (`Clear Done`, `Start Q`, `Stop Q`, `Torrent`). Non-operational items such as *About* reside in the Help menu rather than occupying prime toolbar real estate.

---

### 4.2 XAML Vector Definitions (`src/NT.App/Themes/Controls.xaml`)

```xml
<!-- Classic Toolbar Geometries (Normalized 32x32 Grid, 2.8px Outline Set) -->

<!-- 1. Add URL (Hollow Outline Rounded Plus) -->
<Geometry x:Key="IconAddUrlClassic">
  M 13.5,5 C 13.5,4.17 14.17,3.5 15,3.5 L 17,3.5 C 17.83,3.5 18.5,4.17 18.5,5 L 18.5,13.5 L 27,13.5 C 27.83,13.5 28.5,14.17 28.5,15 L 28.5,17 C 28.5,17.83 27.83,18.5 27,18.5 L 18.5,18.5 L 18.5,27 C 18.5,27.83 17.83,28.5 17,28.5 L 15,28.5 C 14.17,28.5 13.5,27.83 13.5,27 L 13.5,18.5 L 5,18.5 C 4.17,18.5 3.5,17.83 3.5,17 L 3.5,15 C 3.5,14.17 4.17,13.5 5,13.5 L 13.5,13.5 Z
</Geometry>

<!-- 2. Resume (True Closed Dual-Arc Circle with Down Arrow) -->
<Geometry x:Key="IconResumeCircle">
  M 16,4.5 A 11.5,11.5 0 1 0 16,27.5 A 11.5,11.5 0 1 0 16,4.5 Z M 16,10 L 16,21 M 11.5,16.5 L 16,21 L 20.5,16.5
</Geometry>

<!-- 3. Stop (True Closed Dual-Arc Circle with Rounded Square) -->
<Geometry x:Key="IconStopCircle">
  M 16,4.5 A 11.5,11.5 0 1 0 16,27.5 A 11.5,11.5 0 1 0 16,4.5 Z M 13.5,12 H 18.5 C 19.33,12 20,12.67 20,13.5 V 18.5 C 20,19.33 19.33,20 18.5,20 H 13.5 C 12.67,20 12,19.33 12,18.5 V 13.5 C 12,12.67 12.67,12 13.5,12 Z
</Geometry>

<!-- 4. Stop All (Raised 4-Finger Palm Hand) -->
<Geometry x:Key="IconStopAllHand">
  M 10,25.5 L 10,17 C 10,15.8 8.8,15 7.8,15.5 C 7,15.9 6.5,16.8 6.5,17.5 L 6.5,18 C 6.5,22.5 10,26 14.5,26 C 19,26 22.5,22.5 22.5,18 L 22.5,12 C 22.5,11.2 21.8,10.5 21,10.5 C 20.2,10.5 19.5,11.2 19.5,12 L 19.5,9 C 19.5,8.2 18.8,7.5 18,7.5 C 17.2,7.5 16.5,8.2 16.5,9 L 16.5,7 C 16.5,6.2 15.8,5.5 15,5.5 C 14.2,5.5 13.5,6.2 13.5,7 L 13.5,10 C 13.5,9.2 12.8,8.5 12,8.5 C 11.2,8.5 10.5,9.2 10.5,10 L 10.5,25.5
</Geometry>

<!-- 5. Delete (Fluted Trash Can with Lid & Handle) -->
<Geometry x:Key="IconDeleteTrash">
  M 7.5,9 H 24.5 M 13,9 V 6.5 C 13,5.7 13.7,5 14.5,5 H 17.5 C 18.3,5 19,5.7 19,6.5 V 9 M 9.5,11 L 11,24.5 C 11.1,25.4 11.8,26 12.7,26 H 19.3 C 20.2,26 20.9,25.4 21,24.5 L 22.5,11 M 14,14 V 21 M 18,14 V 21
</Geometry>

<!-- 6. Clear Done (Trash Can with Centered Checkmark) -->
<Geometry x:Key="IconDeleteCompletedTrash">
  M 7.5,9 H 24.5 M 13,9 V 6.5 C 13,5.7 13.7,5 14.5,5 H 17.5 C 18.3,5 19,5.7 19,6.5 V 9 M 9.5,11 L 11,24.5 C 11.1,25.4 11.8,26 12.7,26 H 19.3 C 20.2,26 20.9,25.4 21,24.5 L 22.5,11 M 12.5,17.5 L 15,20.5 L 19.5,14.5
</Geometry>

<!-- 7. Options (10-Tooth Scalloped Cogwheel Gear with Closed Bore) -->
<Geometry x:Key="IconGearClassic">
  M 16,4.5 C 17.3,4.5 17.7,5.8 19,6.2 C 20.3,6.6 21.2,5.6 22.3,6.2 C 23.4,6.8 23.3,8.2 24.2,9 C 25.1,9.8 26.5,9.7 27.1,10.8 C 27.7,11.9 26.7,12.8 27.1,14.1 C 27.5,15.4 28.5,16 28.5,17.3 C 28.5,18.6 27.5,19.2 27.1,20.5 C 26.7,21.8 27.7,22.7 27.1,23.8 C 26.5,24.9 25.1,24.8 24.2,25.6 C 23.3,26.4 23.4,27.8 22.3,28.4 C 21.2,29 20.3,28 19,28.4 C 17.7,28.8 17.3,30.1 16,30.1 C 14.7,30.1 14.3,28.8 13,28.4 C 11.7,28 10.8,29 9.7,28.4 C 8.6,27.8 8.7,26.4 7.8,25.6 C 6.9,24.8 5.5,24.9 4.9,23.8 C 4.3,22.7 5.3,21.8 4.9,20.5 C 4.5,19.2 3.5,18.6 3.5,17.3 C 3.5,16 4.5,15.4 4.9,14.1 C 5.3,12.8 4.3,11.9 4.9,10.8 C 5.5,9.7 6.9,9.8 7.8,9 C 8.7,8.2 8.6,6.8 9.7,6.2 C 10.8,5.6 11.7,6.6 13,6.2 C 14.3,5.8 14.7,4.5 16,4.5 Z M 16,13.1 A 4.2,4.2 0 1 0 16,21.5 A 4.2,4.2 0 1 0 16,13.1 Z
</Geometry>

<!-- 8. Scheduler (Dual-Bell Alarm Clock with Closed Dial) -->
<Geometry x:Key="IconSchedulerClock">
  M 16,7.5 A 9.5,9.5 0 1 0 16,26.5 A 9.5,9.5 0 1 0 16,7.5 Z M 16,11.5 V 17 L 19.5,19 M 7.5,8.5 C 8.5,7 10,7.5 10.5,8.5 M 24.5,8.5 C 23.5,7 22,7.5 21.5,8.5 M 10,25.5 L 8,28 M 22,25.5 L 24,28
</Geometry>

<!-- 9. Start Queue (Stacked Cards + Down Arrow + Chevron) -->
<Geometry x:Key="IconQueueStartClassic">
  M 8,7 H 19 C 20.1,7 21,7.9 21,9 V 20 C 21,21.1 20.1,22 19,22 M 5,10 H 15 C 16.1,10 17,10.9 17,12 V 23 C 17,24.1 16.1,25 15,25 H 5 C 3.9,25 3,24.1 3,23 V 12 C 3,10.9 3.9,10 5,10 Z M 10,13.5 V 21.5 M 7,18.5 L 10,21.5 L 13,18.5 M 23.5,16.5 L 26.5,20 L 29.5,16.5
</Geometry>

<!-- 10. Stop Queue (Stacked Cards + Stop Square + Chevron) -->
<Geometry x:Key="IconQueueStopClassic">
  M 8,7 H 19 C 20.1,7 21,7.9 21,9 V 20 C 21,21.1 20.1,22 19,22 M 5,10 H 15 C 16.1,10 17,10.9 17,12 V 23 C 17,24.1 16.1,25 15,25 H 5 C 3.9,25 3,24.1 3,23 V 12 C 3,10.9 3.9,10 5,10 Z M 8,15 H 12 C 12.6,15 13,15.4 13,16 V 20 C 13,20.6 12.6,21 12,21 H 8 C 7.4,21 7,20.6 7,20 V 16 C 7,15.4 7.4,15 8,15 Z M 23.5,16.5 L 26.5,20 L 29.5,16.5
</Geometry>

<!-- 11. Grabber (Globe with Closed Meridian & Step Nodes) -->
<Geometry x:Key="IconGrabberClassic">
  M 16,4 A 7.5,7.5 0 1 0 16,19 A 7.5,7.5 0 1 0 16,4 Z M 16,4 A 3.5,7.5 0 1 0 16,19 A 3.5,7.5 0 1 0 16,4 Z M 8.5,11.5 H 23.5 M 6,25.5 L 10,21 L 14,25.5 M 18,25.5 L 22,21 L 26,25.5
</Geometry>

<!-- 12. Add Torrent / Magnet (Geometric Horseshoe Magnet Outline) -->
<Geometry x:Key="IconTorrentMagnet">
  M 7.5,6.5 V 17.5 A 8.5,8.5 0 0 0 24.5,17.5 V 6.5 H 20 V 17.5 A 4,4 0 0 1 12,17.5 V 6.5 Z M 7.5,11 H 12 M 20,11 H 24.5
</Geometry>
```

---

### 4.3 Control Template & XAML Button Architecture (`MainWindow.xaml`)

```xml
<!-- Vertical Stacked Command Style for the 36px Normalized Grid Toolbar -->
<Style x:Key="Command" TargetType="Button" BasedOn="{StaticResource ToolButton}">
  <Setter Property="Margin" Value="1,1,2,1"/>
  <Setter Property="Padding" Value="6,4,6,4"/>
  <Setter Property="MinHeight" Value="58"/>
  <Setter Property="MinWidth" Value="68"/>
  <Setter Property="HorizontalContentAlignment" Value="Center"/>
  <Setter Property="VerticalContentAlignment" Value="Center"/>
  <Setter Property="FontSize" Value="11.5"/>
  <Setter Property="FontWeight" Value="Medium"/>
  <Setter Property="Cursor" Value="Hand"/>
  <Setter Property="Template">
    <Setter.Value>
      <ControlTemplate TargetType="Button">
        <Grid SnapsToDevicePixels="True">
          <Border x:Name="Chrome" Background="{TemplateBinding Background}"
                  BorderBrush="{TemplateBinding BorderBrush}"
                  BorderThickness="{TemplateBinding BorderThickness}"
                  CornerRadius="{DynamicResource ControlRadius}"/>
          <Border x:Name="HoverOverlay" Background="{DynamicResource SurfaceHoverBrush}"
                  CornerRadius="{DynamicResource ControlRadius}" Opacity="0" IsHitTestVisible="False"/>
          <StackPanel Orientation="Vertical" Margin="{TemplateBinding Padding}"
                      HorizontalAlignment="Center" VerticalAlignment="Center">
            <Viewbox x:Name="GlyphContainer" Width="36" Height="36" Stretch="Uniform"
                     HorizontalAlignment="Center" VerticalAlignment="Center" Margin="0,0,0,3">
              <!-- Fixed 32x32 canvas ensures uniform optical scale and stroke weight across all glyphs -->
              <Canvas Width="32" Height="32">
                <Path x:Name="Glyph"
                      Data="{Binding Path=(local:Ui.Icon), RelativeSource={RelativeSource TemplatedParent}}"
                      Stroke="{DynamicResource InkBrush}"
                      Fill="Transparent"
                      StrokeThickness="2.8"
                      StrokeStartLineCap="Round"
                      StrokeEndLineCap="Round"
                      StrokeLineJoin="Round"
                      Stretch="None"
                      SnapsToDevicePixels="False"/>
              </Canvas>
            </Viewbox>
            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center" RecognizesAccessKey="True">
              <ContentPresenter.Resources>
                <Style TargetType="TextBlock">
                  <Setter Property="Foreground" Value="{DynamicResource InkBrush}"/>
                  <Setter Property="FontSize" Value="11.5"/>
                  <Setter Property="FontWeight" Value="Medium"/>
                  <Setter Property="TextAlignment" Value="Center"/>
                </Style>
              </ContentPresenter.Resources>
            </ContentPresenter>
          </StackPanel>
        </Grid>
        <ControlTemplate.Triggers>
          <Trigger Property="local:Ui.Icon" Value="{x:Null}">
            <Setter TargetName="GlyphContainer" Property="Visibility" Value="Collapsed"/>
          </Trigger>
          <Trigger Property="IsMouseOver" Value="True">
            <Setter TargetName="HoverOverlay" Property="Opacity" Value="1"/>
          </Trigger>
          <Trigger Property="IsPressed" Value="True">
            <Setter TargetName="Chrome" Property="Opacity" Value="0.75"/>
          </Trigger>
          <Trigger Property="IsEnabled" Value="False">
            <Setter TargetName="Chrome" Property="Opacity" Value="0.35"/>
            <Setter Property="Foreground" Value="{DynamicResource DisabledInkBrush}"/>
            <Setter TargetName="GlyphContainer" Property="Opacity" Value="0.35"/>
            <Setter Property="Cursor" Value="Arrow"/>
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>

<!-- Hairline Separator between Logical Button Groups -->
<Style x:Key="CommandSeparator" TargetType="Border">
  <Setter Property="Width" Value="1"/>
  <Setter Property="Height" Value="42"/>
  <Setter Property="Margin" Value="4,0,4,0"/>
  <Setter Property="Background" Value="{DynamicResource BorderBrush}"/>
  <Setter Property="VerticalAlignment" Value="Center"/>
</Style>
```

---

## 5. Main Window Workspace Architecture & Data Flow

### 5.1 Top Command Toolbar XAML Layout
The top toolbar is embedded directly under the main menu bar, with an adaptive canvas background, non-overflowing wrap panel, and crisp untruncated labels:

```xml
<Border DockPanel.Dock="Top" BorderBrush="{DynamicResource BorderBrush}" BorderThickness="0,1,0,1" Padding="6,4" Background="{DynamicResource CanvasBrush}">
  <WrapPanel VerticalAlignment="Center">
    <Button Content="Add URL" Click="Add_Click" Style="{StaticResource Command}" local:Ui.Icon="{StaticResource IconAddUrlClassic}" AutomationProperties.Name="Add URL" ToolTip="Add a download from a link (Ctrl+N)"/>
    <Button x:Name="ResumeButton" Content="Resume" Click="Resume_Click" Style="{StaticResource Command}" local:Ui.Icon="{StaticResource IconResumeCircle}" AutomationProperties.Name="Resume" ToolTip="Resume the selected download"/>
    <Button x:Name="StopButton" Content="Stop" Click="Stop_Click" Style="{StaticResource Command}" local:Ui.Icon="{StaticResource IconStopCircle}" AutomationProperties.Name="Stop" ToolTip="Pause the selected download; it can be resumed later"/>
    <Button x:Name="TopStopAllButton" Content="Stop All" Click="PauseAll_Click" Style="{StaticResource Command}" IsEnabled="{Binding IsEnabled, ElementName=PauseAllButton}" local:Ui.Icon="{StaticResource IconStopAllHand}" AutomationProperties.Name="Stop All" ToolTip="Pause every active, queued and scheduled download"/>
    <Button x:Name="RemoveButton" Content="Delete" Click="Remove_Click" Style="{StaticResource Command}" local:Ui.Icon="{StaticResource IconDeleteTrash}" AutomationProperties.Name="Delete" ToolTip="Remove the selected download (Delete)"/>
    <Button x:Name="TopRemoveCompletedButton" Content="Clear Done" Click="RemoveCompleted_Click" Style="{StaticResource Command}" local:Ui.Icon="{StaticResource IconDeleteCompletedTrash}" AutomationProperties.Name="Clear Done" ToolTip="Remove finished downloads from the list"/>
    <Border Style="{StaticResource CommandSeparator}"/>
    <Button x:Name="Options" Content="Options" Click="Settings_Click" Style="{StaticResource Command}" local:Ui.Icon="{StaticResource IconGearClassic}" AutomationProperties.Name="Options" ToolTip="Application options and settings"/>
    <Button x:Name="ScheduleButton" Content="Scheduler" Click="Schedule_Click" Style="{StaticResource Command}" local:Ui.Icon="{StaticResource IconSchedulerClock}" AutomationProperties.Name="Scheduler" ToolTip="Schedule the selected download for later"/>
    <Border Style="{StaticResource CommandSeparator}"/>
    <Button x:Name="StartQueueButton" Content="Start Q" Click="StartQueue_Click" Style="{StaticResource Command}" local:Ui.Icon="{StaticResource IconQueueStartClassic}" AutomationProperties.Name="Start Queue" ToolTip="Start downloading queued items"/>
    <Button x:Name="StopQueueButton" Content="Stop Q" Click="StopQueue_Click" Style="{StaticResource Command}" local:Ui.Icon="{StaticResource IconQueueStopClassic}" AutomationProperties.Name="Stop Queue" ToolTip="Stop the queue and pause its active downloads"/>
    <Border Style="{StaticResource CommandSeparator}"/>
    <Button x:Name="GrabberButton" Content="Grabber" Click="Bulk_Click" Style="{StaticResource Command}" local:Ui.Icon="{StaticResource IconGrabberClassic}" AutomationProperties.Name="Grabber" ToolTip="Batch import / grab links"/>
    <Button x:Name="AddTorrentButton" Content="Torrent" Click="AddTorrent_Click" Style="{StaticResource Command}" local:Ui.Icon="{StaticResource IconTorrentMagnet}" AutomationProperties.Name="Add Torrent" ToolTip="Open a .torrent file or magnet link (Ctrl+T)"/>
  </WrapPanel>
</Border>
```

---

### 5.2 Decoupled UI Dispatcher & Event Buffering Architecture

To eliminate UI freezing during high-throughput downloads (e.g., 100+ MB/s over 32 concurrent connections), N&T implements a decoupled snapshot reconciliation loop that handles additions, updates, and deletions atomically:

```csharp
// Architecture from MainWindow.xaml.cs
// Engine Changed events arrive on thread-pool threads; MainWindow buffers them
// and reconciles UI state on a 500 ms DispatcherTimer.
private void SetupEngineEventBuffering()
{
    _updateTimer = new DispatcherTimer(DispatcherPriority.Normal)
    {
        Interval = TimeSpan.FromMilliseconds(500)
    };
    _updateTimer.Tick += (_, _) => ApplyBufferedQueueUpdates();
    _updateTimer.Start();

    _manager.Changed += _ =>
    {
        // Signal dirty flag; never invoke Dispatcher per network packet
        Interlocked.Exchange(ref _hasPendingChanges, 1);
    };
}

private void ApplyBufferedQueueUpdates()
{
    if (Interlocked.Exchange(ref _hasPendingChanges, 0) == 0) return;

    var snapshots = _manager.Jobs; // Detached immutable snapshots
    var activeIds = new HashSet<string>(snapshots.Count, StringComparer.Ordinal);

    foreach (var snapshot in snapshots)
    {
        activeIds.Add(snapshot.Id);
        if (_rowLookup.TryGetValue(snapshot.Id, out var row))
        {
            // DownloadRow.Update only raises PropertyChanged when observable values change
            row.Update(snapshot);
        }
        else
        {
            var newRow = new DownloadRow(snapshot);
            _rows.Add(newRow);
            _rowLookup[snapshot.Id] = newRow;
        }
    }

    // Prune rows deleted from the engine so UI state never drifts
    for (int i = _rows.Count - 1; i >= 0; i--)
    {
        if (!activeIds.Contains(_rows[i].Id))
        {
            _rowLookup.Remove(_rows[i].Id);
            _rows.RemoveAt(i);
        }
    }
}
```

---

### 5.3 Virtualization-Safe SmoothProgressBar (`src/NT.App/SmoothProgressBar.cs`)

Raw network chunk arrivals cause standard progress bars to jump erratically. `SmoothProgressBar` animates values over 250 ms using a frozen shared quadratic ease-out curve while safely clearing animations when WPF virtualized list rows are unloaded or recycled:

```csharp
// From src/NT.App/SmoothProgressBar.cs
public static class SmoothProgressBar
{
    private static readonly IEasingFunction SharedEase = CreateFrozenEase();

    private static IEasingFunction CreateFrozenEase()
    {
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    public static readonly DependencyProperty SmoothValueProperty =
        DependencyProperty.RegisterAttached(
            "SmoothValue",
            typeof(double),
            typeof(SmoothProgressBar),
            new PropertyMetadata(0.0, OnSmoothValueChanged));

    public static double GetSmoothValue(ProgressBar bar) => (double)bar.GetValue(SmoothValueProperty);
    public static void SetSmoothValue(ProgressBar bar, double value) => bar.SetValue(SmoothValueProperty, value);

    private static void OnSmoothValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ProgressBar bar) return;

        // Detach running animations when a virtualized container unloads or recycles
        bar.Unloaded -= OnBarUnloaded;
        bar.Unloaded += OnBarUnloaded;
        bar.DataContextChanged -= OnBarDataContextChanged;
        bar.DataContextChanged += OnBarDataContextChanged;

        double target = (double)e.NewValue;
        if (!double.IsFinite(target)) target = 0;
        target = Math.Clamp(target, bar.Minimum, bar.Maximum);

        if (bar.IsIndeterminate) return;

        double current = bar.Value;
        if (!bar.IsLoaded || Math.Abs(current - target) < 0.1 || !SystemParameters.ClientAreaAnimation)
        {
            bar.BeginAnimation(RangeBase.ValueProperty, null);
            bar.Value = target;
            return;
        }

        // FillBehavior.Stop prevents animation clock holdovers during container recycling
        bar.Value = target;
        var anim = new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(250))
        {
            EasingFunction = SharedEase,
            FillBehavior = FillBehavior.Stop
        };
        bar.BeginAnimation(RangeBase.ValueProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    private static void OnBarUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is ProgressBar bar)
            bar.BeginAnimation(RangeBase.ValueProperty, null);
    }

    private static void OnBarDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is ProgressBar bar)
        {
            bar.BeginAnimation(RangeBase.ValueProperty, null);
            bar.Value = Math.Clamp(GetSmoothValue(bar), bar.Minimum, bar.Maximum);
        }
    }
}
```

---

## 6. Dialogs & Modeless Windows: UI & Functional Logic

### 6.1 Add Download Dialog (`AddDownloadWindow.xaml.cs`)

The Add Download dialog handles URL ingestion, adaptive media stream detection, smart category routing, duplicate file checks, and directory browsing. Streaming portal URLs (such as YouTube or HLS/DASH manifests) are explicitly routed to the `Video` category without fabricating a synthetic raw HTTP filename, deferring final filename and container resolution to the media extractor pipeline:

```csharp
// From src/NT.App/AddDownloadWindow.xaml.cs
private void UpdateDefaultPath()
{
    if (_pathEdited || _programmatic) return;
    try
    {
        _programmatic = true;
        string rawUrl = UrlInput.Text.Trim();
        string candidateName = NameInput.Text.Trim();

        if (string.IsNullOrEmpty(rawUrl))
        {
            PathInput.Text = _defaultDownloadDirectory;
            return;
        }

        // Adaptive video portals and HLS/DASH manifests route to Video category;
        // final title & container are resolved by the Media Extractor Pipeline (Section 7.2)
        if (MediaUrlDetector.IsAdaptiveMediaUrl(rawUrl))
        {
            PathInput.Text = _categoryPathResolver != null
                ? _categoryPathResolver(CategoryHelper.Category.Video)
                : _defaultDownloadDirectory;
            return;
        }

        if (string.IsNullOrEmpty(candidateName) && Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
        {
            candidateName = Path.GetFileName(uri.LocalPath);
        }

        string folder = _pathResolver != null && !string.IsNullOrEmpty(candidateName)
            ? _pathResolver(candidateName)
            : _defaultDownloadDirectory;

        PathInput.Text = folder;
    }
    finally { _programmatic = false; }
}

private void Browse_Click(object sender, RoutedEventArgs e)
{
    string initial = !string.IsNullOrWhiteSpace(PathInput.Text) && Directory.Exists(PathInput.Text.Trim())
        ? PathInput.Text.Trim()
        : _defaultDownloadDirectory;

    var dialog = new Microsoft.Win32.OpenFolderDialog
    {
        Title = "Select download folder",
        InitialDirectory = initial
    };
    if (dialog.ShowDialog(this) == true)
    {
        PathInput.Text = dialog.FolderName;
        _pathEdited = true;
    }
}
```

---

### 6.2 Smart Category Helper (`src/NT.App/CategoryHelper.cs`)

Downloads are automatically sorted into dedicated subdirectories based on MIME types and file extensions:

```csharp
// From src/NT.App/CategoryHelper.cs
public static class CategoryHelper
{
    public enum Category { Programs, Compressed, Music, Video, Documents, General }

    private static readonly HashSet<string> ProgramExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".exe", ".msi", ".dmg", ".pkg", ".deb", ".rpm" };
    private static readonly HashSet<string> CompressedExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz" };
    private static readonly HashSet<string> MusicExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".flac", ".wav", ".aac", ".m4a", ".ogg", ".wma" };
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v" };
    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt" };

    public static Category GetCategory(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(ext)) return Category.General;
        if (ProgramExtensions.Contains(ext)) return Category.Programs;
        if (CompressedExtensions.Contains(ext)) return Category.Compressed;
        if (MusicExtensions.Contains(ext)) return Category.Music;
        if (VideoExtensions.Contains(ext)) return Category.Video;
        if (DocumentExtensions.Contains(ext)) return Category.Documents;
        return Category.General;
    }

    public static string GetDownloadPath(string fileName, AppSettings settings)
    {
        var cat = GetCategory(fileName);
        return GetCategoryFolder(cat, settings);
    }
}
```

---

## 7. Core Download Engine Mechanics, Media & BitTorrent

N&T dispatches each job to one of three specialized protocol engines unified behind a single `IDownloadBackend` abstraction and governed by the same global bandwidth limiter and queue scheduler.

### 7.1 Multi-Connection Dynamic Segmentation (HTTP / HTTPS)

N&T achieves maximum network saturation through parallel byte-range requests (`Range: bytes=X-Y`). Each active segment worker checks its dynamic upper bound (`Volatile.Read(ref segment.Length)`) on every read iteration, allowing `SplitSegment` to shrink an active range atomically without overlapping writes or closing the donor connection:

```csharp
// From src/NT.Core/SegmentScheduler.cs
private async Task DownloadSegmentsAsync(Work w, Probe probe, CancellationToken token)
{
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
    var running = new Dictionary<Segment, SegmentRunner>();

    try
    {
        while (true)
        {
            linked.Token.ThrowIfCancellationRequested();

            // 1. Reap completed segment workers and propagate fatal failures cleanly
            foreach (var pair in running.Where(p => p.Value.Task.IsCompleted).ToArray())
            {
                running.Remove(pair.Key);
                try
                {
                    await pair.Value.Task.ConfigureAwait(false);
                }
                catch when (!linked.IsCancellationRequested)
                {
                    // Cancel sibling workers immediately on unrecoverable error
                    linked.Cancel();
                    throw;
                }
                finally
                {
                    pair.Value.Cancellation.Dispose();
                }
            }

            // 2. Spawn workers for pending unstarted segments up to MaxSegments
            Segment[] pending;
            lock (gate)
            {
                pending = w.Segments
                    .Where(s => s.Done < Volatile.Read(ref s.Length) && !running.ContainsKey(s))
                    .Take(options.MaxSegments - running.Count)
                    .ToArray();
            }

            foreach (var s in pending)
            {
                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                lock (gate) s.Active = true;
                // RunSegmentOwnedAsync enforces bounded exponential backoff retries
                // and stops reading as soon as s.Done >= Volatile.Read(ref s.Length)
                var task = RunSegmentOwnedAsync(w, s, probe, cancellation.Token);
                running.Add(s, new SegmentRunner(task, cancellation));
            }

            if (running.Count == 0) return; // All byte ranges completed

            // 3. Dynamic Sub-segmentation: Atomically split the largest active remaining range
            Segment? candidate = null;
            lock (gate)
            {
                if (options.EnableDynamicSegmentation && options.MaxSegments > 1 &&
                    running.Count < options.MaxSegments && w.Segments.Count < MaximumShards)
                {
                    candidate = w.Segments
                        .Where(s => s.Active && (Volatile.Read(ref s.Length) - s.Done) >= options.MinimumSegmentSize * 2)
                        .OrderByDescending(s => Volatile.Read(ref s.Length) - s.Done)
                        .FirstOrDefault();
                }
            }

            if (candidate != null)
            {
                // Shrinks candidate.Length via Interlocked.Exchange under gate,
                // then appends the upper half as a new pending Segment.
                // Donor loop clamps buffer reads to remaining = Volatile.Read(ref s.Length) - s.Done.
                SplitSegmentAtomic(w, candidate);
                continue; // Immediately spawn worker for the newly split shard
            }

            // 4. Event-driven wait: wake immediately when any worker completes or after split cadence
            var waitTasks = running.Values.Select(r => r.Task)
                .Append(Task.Delay(200, linked.Token));
            await Task.WhenAny(waitTasks).ConfigureAwait(false);
        }
    }
    finally
    {
        foreach (var runner in running.Values)
        {
            runner.Cancellation.Cancel();
            runner.Cancellation.Dispose();
        }
    }
}
```

**Transient Fault Recovery Policy**:
- Network timeouts, `502`/`503`/`504`, and `429 Retry-After` responses trigger bounded exponential backoff (`1s → 2s → 4s → 8s → 16s`, max 5 retries per segment) with jitter.
- If the server drops range support mid-transfer (`200 OK` instead of `206 Partial Content`), the engine gracefully collapses to a single-stream sequential download and logs the downgrade.

---

### 7.2 Adaptive Media Streams & Extractor Pipeline (HLS / DASH / Video Portals)

When `MediaUrlDetector.IsAdaptiveMediaUrl` matches a streaming portal URL or an `.m3u8` / `.mpd` manifest intercepted by the browser extension:
1. **Metadata & Format Resolution**: The engine resolves available video/audio streams (codec, resolution, bitrate, and container) either via native HLS/DASH manifest parsing or through a sandboxed pluggable extractor process (`yt-dlp` when configured by the user).
2. **Parallel Track Acquisition**: Separate adaptive video and audio streams are downloaded into isolated temporary `.part` tracks using the multi-segment scheduler.
3. **Lossless Muxing**: Once both tracks finish, a local `FFmpeg` muxing pass remuxes the streams (`-c copy`) into the target `.mp4` or `.mkv` container and atomically moves the completed file into the `Video` category folder.

---

### 7.3 BitTorrent & Magnet Protocol Engine

Backing the `Torrent Add Window` (Section 3.2) and the `Torrent` toolbar command:
- **Protocol Capabilities**: Supports `.torrent` metadata files and `magnet:?xt=urn:btih:` URIs, with DHT, Peer Exchange (PEX), HTTP/UDP trackers, and piece-level SHA-1/SHA-256 hash verification.
- **Selective File Orchestration**: Users can inspect the torrent tree in `Torrent Add Window`, toggle individual files on/off, and assign per-file priorities (`High`, `Normal`, `Low`, `Skip`) before committing to the queue.
- **Unified Resource Governance**: Torrent jobs obey the exact same global speed limits, scheduler windows, disk pre-allocation rules, and atomic `queue.json` state checkpoints as HTTP downloads.
- **1.5.0 Pro Management & Heatmaps**: Active download/seed caps, queue reordering, force start, cumulative seed ratio tracking, unlocked hash recheck, safe cross-volume storage relocation, `.torrent` authoring (`TorrentCreateWindow`), RSS subscriptions with `NonBacktracking` regex auto-download (`TorrentRssWindow`), BEP 19 WebSeeds, IP blocklist/peer banning, NIC binding, and `PieceMapControl` piece completion + availability bars inside `TorrentDetailsWindow`.

### 7.4 LinkGrabber, Hoster Probing & Package Orchestration (`LinkGrabberWindow`)

Backing the toolbar `LinkGrabber` button and `Ctrl+G`:
- **Package Extraction & Probing**: `LinkGrabberService` parses plain/HTML link dumps, `[01-10]` URL patterns, `.metalink`/`.meta4` (DTD prohibited), and `.crawljob` containers, probes hosters concurrently (`GoFile`, `Pixeldrain`, `MediaFire`, `Krakenfiles`, `Buzzheavier`, `Vikingfile`, `Cyberfile`, `1fichier`, `Google Drive`, `Dropbox`, `GitHub Releases`, `Mega.nz`, plus Debrid via DPAPI-encrypted keys), groups multi-part archives by filename stem, and links mirrors safely via `SsrfHttpGuard`.
- **Multi-Format Extraction**: `ArchiveExtractor` uses `SharpCompress` to extract `.zip`, `.rar`, `.7z`, `.tar.*`, and multi-volume sets (`.partN.rar`, `.7z.001`, `.zip.001`) using user-managed DPAPI archive password lists while guarding against symlink escapes, path traversal, and decompression bombs.

---

## 8. Native Messaging Bridge & IPC Protocol

The browser extension communicates with the desktop app via a lightweight, **standard-privilege (non-elevated)** Chromium native messaging executable (`NT.NativeHost.exe`) bridged to the WPF desktop process over a local Windows named pipe. Running both processes at the same Windows Integrity Level guarantees uninterrupted `stdio` framing from Chromium and permits secure connection to the `CurrentUserOnly` pipe without UAC boundary failures.

```
┌─────────────────────────┐    Stdio Wire Frame     ┌─────────────────────────┐
│ Chromium Browser (MV3)  │ <=====================> │ NT.NativeHost.exe       │
└─────────────────────────┘  4-byte Length + JSON   │ (Standard User Priv.)   │
                                                    └─────────────────────────┘
                                                                 ▲
                                                                 │ Named Pipe:
                                                                 │ NT.Downloads
                                                                 ▼
                                                    ┌─────────────────────────┐
                                                    │ NT.App (WPF Desktop)    │
                                                    └─────────────────────────┘
```

### 8.1 Wire Protocol Frame Format
- **Browser-to-Host**: 4-byte little-endian integer prefix representing frame length in bytes, followed by UTF-8 encoded JSON. Buffer capped at 64 KiB.
- **Pipe-to-App**: `NT.Downloads` (`PipeOptions.CurrentUserOnly`). Single-line JSON terminated with `\n`.
- **Heartbeat & Keep-Alive Discipline**: While the user is deciding in `AddDownloadWindow`, `NT.NativeHost` emits `{"pending": true}` every 15 seconds to prevent browser process timeouts.

---

## 9. Chromium MV3 Extension UI & Sniffer Specification

### 9.1 CSS Design Tokens & Media Sniffer UI
Defined in `extension/popup.css`, the extension matches the desktop app's aesthetic and unified `nt-` naming convention:

```css
/* Ambient breathing connection dot animation from extension/popup.css */
.status-indicator.online .status-dot {
  background: #10b981;
  box-shadow: 0 0 5px rgba(16, 185, 129, 0.65);
  animation: nt-pulse 2.5s infinite;
}

@keyframes nt-pulse {
  0%, 100% { opacity: 1; transform: scale(1); }
  50% { opacity: 0.6; transform: scale(1.15); }
}
```

### 9.2 Theme-Adaptive Floating Media Ribbon (`extension/content.js`)
The media ribbon attaches directly to HTML5 video elements within a closed Shadow DOM, automatically adapting to Light and Dark color schemes via `prefers-color-scheme` and scoping drag cursors strictly to the drag handle:

```javascript
// From extension/content.js
// Mounts inside a closed shadow root to isolate styles completely from host website CSS
const shadow = host.attachShadow({ mode: 'closed' });
shadow.innerHTML = `
  <style>
    :host {
      --nt-bg: rgba(19, 25, 32, 0.94);
      --nt-border: rgba(40, 51, 62, 0.85);
      --nt-ink: #f1f5f9;
      --nt-select-bg: rgba(30, 41, 59, 0.95);
      --nt-accent: #0f766e;
      --nt-accent-ink: #ffffff;
    }
    @media (prefers-color-scheme: light) {
      :host {
        --nt-bg: rgba(248, 250, 252, 0.96);
        --nt-border: rgba(203, 213, 225, 0.95);
        --nt-ink: #0f172a;
        --nt-select-bg: #ffffff;
        --nt-accent: #0f766e;
        --nt-accent-ink: #ffffff;
      }
    }
    .nt-ribbon {
      position: absolute;
      z-index: 2147483647;
      display: flex;
      align-items: center;
      gap: 8px;
      padding: 6px 12px;
      background: var(--nt-bg);
      border: 1px solid var(--nt-border);
      border-radius: 6px;
      backdrop-filter: blur(8px);
      box-shadow: 0 4px 16px rgba(0, 0, 0, 0.28);
      color: var(--nt-ink);
      font: 12px/1.4 'Segoe UI', system-ui, sans-serif;
      cursor: default;
      user-select: none;
    }
    .nt-drag-handle {
      cursor: move;
      font-weight: 600;
    }
    .nt-select {
      background: var(--nt-select-bg);
      color: var(--nt-ink);
      border: 1px solid var(--nt-border);
      border-radius: 4px;
      padding: 3px 6px;
      font: inherit;
      cursor: pointer;
    }
    .nt-btn {
      background: var(--nt-accent);
      color: var(--nt-accent-ink);
      border: none;
      padding: 4px 10px;
      border-radius: 4px;
      font-weight: 600;
      cursor: pointer;
    }
  </style>
  <div class="nt-ribbon" id="ribbonBar">
    <span class="nt-drag-handle" id="dragHandle">Download Video</span>
    <select class="nt-select" id="qualitySelect"></select>
    <button class="nt-btn" id="dlBtn">Download</button>
  </div>
`;
```

---

## 10. State Persistence, Recovery & Process Isolation

### 10.1 Atomic JSON State Checkpoints
Queue mutations are persisted atomically to prevent file corruption during sudden system shutdowns:
1. State is serialized to a temporary buffer file (`queue.json.tmp`).
2. An exclusive lock (`queue.lock`) is acquired.
3. Win32 `File.Replace` atomically swaps `queue.json.tmp` into `queue.json`.
4. If deserialization fails upon restart, the engine fails closed and creates a backup (`queue.corrupt.json`), refusing to overwrite user state.

### 10.2 Environment Isolation via `NT_STATE_DIR`
Setting `NT_STATE_DIR=<directory>` isolates all instance state (with `NDM_STATE_DIR` supported as a deprecated fallback alias):
- Relocates settings, queue, and logs to the targeted directory.
- Derives a distinct single-instance mutex (`Local\NT.App.<hash12>`).
- Creates an isolated named pipe (`NT.Downloads.<hash12>`), enabling test runners and secondary instances to operate side-by-side with production without data collisions.

---

## 11. Verification Suites & Build Quality Gates

Every build is validated locally through `build.ps1` before publishing:

```powershell
# 1. Execute full verification gate and compile
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1

# 2. Package standalone MSI installer
powershell -NoProfile -ExecutionPolicy Bypass -File build-installer.ps1
```

### 11.1 The Forbidden-Name Gate
The final step of `build.ps1` runs an exhaustive scan across all text files, markdown documents, source files, and first-party binaries. The build **immediately aborts** if any legacy third-party trademark names are detected. External software must always be referred to generically as *"legacy download managers"* or *"third-party torrent clients"*.