using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace PaperBridge;

public partial class MainWindow
{
    private WindowsPaperTray[]? routingTrays;
    private string? routingQueue;

    private void UpdatePaperRoutingControls(WindowsQueue? queue, DriverProfile? profile)
    {
        if (PaperRoutingPanel is null) return;
        if (routingQueue != queue?.Name)
        {
            routingQueue = queue?.Name;
            PaperRoutingIssue.Text = "";
        }
        PaperRoutingPanel.IsEnabled = queue is not null && NativePrint.IsPhysical(queue) && settingsAvailable;
        if (RoutePaper.ItemsSource is null)
        {
            RoutePaper.ItemsSource = PaperDimensions.Standard.Select(form => new MediaSize(form.Name, form.Size.WidthUm, form.Size.HeightUm))
                .Append(new MediaSize("Custom", 0, 0)).ToArray();
            RoutePaper.SelectedIndex = 0;
        }
        if (!ReferenceEquals(routingTrays, profile?.PaperTrays))
        {
            var previous = RouteTray.SelectedItem;
            routingTrays = profile?.PaperTrays;
            RouteTray.ItemsSource = routingTrays;
            RouteTray.SelectedItem = previous;
            if (RouteTray.SelectedIndex < 0) RouteTray.SelectedIndex = 0;
        }

        var policy = queue is null ? null : settings.PaperRouting.GetValueOrDefault(queue.Name);
        var available = profile is { Version: not "Unavailable" } && routingTrays is { Length: > 0 };
        var stale = policy is not null && queue is not null && profile is not null && !policy.Matches(queue, profile.Version);
        if (!ReferenceEquals(PaperRoutes.ItemsSource, policy?.Routes))
        {
            var selected = PaperRoutes.SelectedItem;
            PaperRoutes.ItemsSource = policy?.Routes;
            PaperRoutes.SelectedItem = selected;
            if (PaperRoutes.SelectedIndex < 0) PaperRoutes.SelectedIndex = 0;
        }
        SavePaperRoute.IsEnabled = available && !stale;
        MixedPaperButton.IsEnabled = policy is not null && (policy.MixedPdf ||
            available && !stale && policy.Routes.Select(route => route.Tray.Id).Distinct().Skip(1).Any());
        MixedPaperButton.Content = policy?.MixedPdf == true ? "Disable mixed PDF sizes" : "Enable mixed PDF sizes";
        DashboardTrayRouting.IsChecked = policy?.UseForDashboard == true;
        DashboardTrayRouting.IsEnabled = policy is not null && (policy.UseForDashboard || available && !stale && policy.Routes.Length > 0);
        PaperRoutingStatus.Text = stale ? "The printer or driver changed. Remove the previous mappings and verify the trays again." :
            !available ? "Windows has no verified source list for editing. Refresh this printer to try again." :
            policy is null ? "Windows selects the tray. Save a mapping to assign a specific source to a paper size." :
            policy.MixedPdf ? "Mixed PDF sizes enabled. Unmapped sizes are blocked before printing." :
            "Mapped sources are used automatically. Unmapped sizes are blocked before printing.";
    }

    private void OnRoutePaperChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RouteCustom is not null)
            RouteCustom.Visibility = RoutePaper.SelectedItem is MediaSize { Width: 0 } ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnPaperRouteSelected(object sender, SelectionChangedEventArgs e)
    {
        if (RemovePaperRoute is not null) RemovePaperRoute.IsEnabled = PaperRoutes.SelectedItem is PaperTrayRoute;
    }

    private void SaveTrayRoute(object sender, RoutedEventArgs e)
    {
        if (!settingsAvailable || Printers.SelectedItem is not WindowsQueue queue || !NativePrint.IsPhysical(queue) ||
            !SameQueue(queue, selectedProfileQueue) || selectedProfile is not { Version: not "Unavailable" } profile ||
            RouteTray.SelectedItem is not WindowsPaperTray tray || RoutePaper.SelectedItem is not MediaSize choice) return;

        var paper = new PaperDimensions(choice.Width, choice.Height);
        if (choice.Width == 0)
        {
            if (!TryEdge(RouteWidth.Text, 500, out var width) || !TryEdge(RouteHeight.Text, 710, out var height) || width > height)
            {
                PaperRoutingIssue.Text = "Enter the short edge first. Use 50–500 mm by 50–710 mm and match the custom form in Windows.";
                return;
            }
            paper = PaperDimensions.For(width, height);
        }
        var previous = settings.PaperRouting.GetValueOrDefault(queue.Name);
        if (previous is not null && !previous.Matches(queue, profile.Version)) return;
        var otherRoutes = previous?.Routes.Where(route => route.Paper != paper) ?? [];
        var routes = otherRoutes.Append(new PaperTrayRoute(paper, tray)).OrderBy(route => route.Paper.Label, StringComparer.CurrentCulture).ToArray();
        if (routes.Length > 100)
        {
            PaperRoutingIssue.Text = "Remove an existing mapping before adding another paper size.";
            return;
        }
        WritePaperRouting(queue, new(queue.Driver, queue.Port, profile.Version, previous?.MixedPdf == true, routes,
            previous?.UseForDashboard == true));
    }

    private static bool TryEdge(string text, int max, out int micrometres)
    {
        micrometres = 0;
        if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite,
            CultureInfo.CurrentCulture, out var value) || value < 50 || value > max) return false;
        micrometres = (int)Math.Round(value * 1000);
        return true;
    }

    private void RemoveTrayRoute(object sender, RoutedEventArgs e)
    {
        if (Printers.SelectedItem is not WindowsQueue queue || PaperRoutes.SelectedItem is not PaperTrayRoute selected ||
            !settings.PaperRouting.TryGetValue(queue.Name, out var policy)) return;
        var remaining = policy.Routes.Where(route => route != selected).ToArray();
        WritePaperRouting(queue, remaining.Length == 0 ? null : policy with
        {
            Routes = remaining,
            MixedPdf = policy.MixedPdf && remaining.Select(route => route.Tray.Id).Distinct().Skip(1).Any()
        });
    }

    private void ToggleMixedPaper(object sender, RoutedEventArgs e)
    {
        if (Printers.SelectedItem is WindowsQueue queue && settings.PaperRouting.TryGetValue(queue.Name, out var policy))
            WritePaperRouting(queue, policy with { MixedPdf = !policy.MixedPdf });
    }

    private void ToggleDashboardTrayRouting(object sender, RoutedEventArgs e)
    {
        if (Printers.SelectedItem is not WindowsQueue queue || !settings.PaperRouting.TryGetValue(queue.Name, out var policy)) return;
        var enable = DashboardTrayRouting.IsChecked == true;
        DashboardTrayRouting.IsChecked = policy.UseForDashboard;
        WritePaperRouting(queue, policy with { UseForDashboard = enable });
    }

    private void WritePaperRouting(WindowsQueue queue, PrinterPaperRouting? policy)
    {
        if (!settingsAvailable) return;
        if (checkingPrint || queuingPrint)
        {
            PaperRoutingIssue.Text = "Wait for the current local file check or submission before editing paper settings.";
            return;
        }
        var routes = new Dictionary<string, PrinterPaperRouting>(settings.PaperRouting, StringComparer.OrdinalIgnoreCase);
        if (policy is null) routes.Remove(queue.Name);
        else routes[queue.Name] = policy;
        if (!SaveSettings(settings with { PaperRouting = routes }))
        {
            PaperRoutingIssue.Text = "Windows could not save these paper settings.";
            return;
        }
        checkedPrint = null;
        PaperRoutingIssue.Text = "Paper and tray settings saved.";
        UpdateSelectedPrinter();
    }
}
