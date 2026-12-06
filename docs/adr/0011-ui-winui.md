# 0011. GUI with WinUI (Windows App SDK 2.x)

- Status: Accepted
- Date: 2026-12-02

## Context

Options considered:

- **WPF with the built-in Fluent theme:** WPF is mature, but the theme is still experimental in .NET 10, and WPF reads as legacy.
- **WPF UI (lepoco):** used in the legacy app; it felt shallow and hard to extend.
- **Blazor Hybrid with Fluent UI Blazor v5:** carries WebView2 overhead and does not feel native.
- **MAUI or Uno:** extra layers for an app that only targets Windows.

WinUI is Microsoft's current native UI:

- It is now developed in the open.
- It is named as the basis of the Windows 11 "native apps" push.
- Windows App SDK 2.7 shipped in November 2026.

## Decision

- **Framework:** **WinUI on Windows App SDK 2.x**, unpackaged and self-contained (`WindowsPackageType=None`, `WindowsAppSDKSelfContained=true`), shipped inside the MSI.
  - The SDK version is pinned and upgraded deliberately, because releases are frequent.
- **Architecture:** MVVM with CommunityToolkit.Mvvm; DI with Generic Host.
- **Restore browser:** a **flattened, virtualized tree** built on `ItemsView`. `TreeView` is slow on large hierarchies.
- **Tray and notifications:**
  - The GUI starts at logon as a **tray app** and keeps running when its window is closed.
  - The service streams events to the GUI, which shows toasts through Windows App SDK `AppNotifications`. Elevated processes and services cannot show toasts.
- **Screens:**
  - **Setup wizard:** destination → password → recovery key confirmation → sources (smart suggestions) → schedule → first backup.
  - **Home:** status, next run, repository usage, warnings.
  - **Plans** and **Repositories:** management screens.
  - **Restore:** timeline, browser, search across snapshots, file history.
  - **Activity:** run history and run details.
  - **Settings.**
  - **Tray menu:** back up now, pause, last status.
- **Onboarding goal:** a non-technical user gets a first backup in about two minutes.
- **Localization:** English and Turkish via `.resw`, following the system language unless the user picks one in Settings. A new choice applies at once: the app reads its resources in the new language and builds the window's content (and its ViewModels) again; the tray menu and Home, which live as long as the app, build their text again.
- **Accessibility:** full keyboard navigation, AutomationProperties for Narrator, high-contrast support. Checked with Accessibility Insights.

## Consequences

- There is no visual XAML designer. Hot Reload and Live Visual Tree make up for most of that.
- XAML, MVVM and binding skills carry over directly to WPF work.
