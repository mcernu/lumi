using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Lumi;

/// <summary>Small dark dialog: a title, optional text fields, Cancel / confirm.</summary>
internal static class Prompt
{
    /// <summary>Yes/no question with an optional explanation line.</summary>
    public static bool Confirm(Window owner, string title, string message, string confirm, string cancel = "Annulla") =>
        Ask(owner, title, [], confirm, message, cancel) is not null;

    public static string[]? Ask(Window owner, string title, IReadOnlyList<(string Label, string Value)> fields, string confirm, string? message = null, string cancelText = "Annulla")
    {
        var dialog = new Window
        {
            Owner = owner,
            Title = "Lumi",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Background = (Brush)owner.FindResource("PanelBrush"),
            Foreground = (Brush)owner.FindResource("InkBrush"),
            FontFamily = owner.FontFamily
        };
        dialog.SourceInitialized += (_, _) => WindowChrome.UseDarkTitleBar(dialog);

        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 19, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) });
        if (!string.IsNullOrWhiteSpace(message))
            panel.Children.Add(new TextBlock { Text = message, FontSize = 13, Foreground = (Brush)owner.FindResource("MutedBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, -6, 0, 16) });

        var boxes = new List<TextBox>();
        foreach (var (label, value) in fields)
        {
            panel.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = (Brush)owner.FindResource("MutedBrush"), Margin = new Thickness(2, 0, 0, 6) });
            var box = new TextBox { Text = value, Style = (Style)owner.FindResource("DialogField"), Margin = new Thickness(0, 0, 0, 14) };
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) dialog.DialogResult = true; };
            boxes.Add(box);
            panel.Children.Add(box);
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
        var cancel = new Button { Content = cancelText, Foreground = (Brush)owner.FindResource("MutedBrush"), Padding = new Thickness(16, 9, 16, 9) };
        var ok = new Button
        {
            Content = confirm,
            Background = (Brush)owner.FindResource("AuroraHorizontal"),
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(20, 9, 20, 9),
            Margin = new Thickness(8, 0, 0, 0)
        };
        cancel.Click += (_, _) => dialog.DialogResult = false;
        ok.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.Loaded += (_, _) =>
        {
            if (boxes.FirstOrDefault() is { } first)
            {
                first.Focus();
                first.SelectAll();
            }
        };

        return dialog.ShowDialog() == true ? boxes.Select(box => box.Text).ToArray() : null;
    }
}

/// <summary>Google sign-in for YouTube, in the same profile as the player. Closes itself once signed in.</summary>
internal sealed class SignInWindow : Window
{
    private readonly Microsoft.Web.WebView2.Wpf.WebView2 _web = new();
    private bool _visitedGoogle;

    public SignInWindow()
    {
        Title = "Accedi a YouTube";
        Width = 520;
        Height = 720;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(25, 25, 27));
        Content = _web;
        SourceInitialized += (_, _) => WindowChrome.UseDarkTitleBar(this);
        Loaded += async (_, _) =>
        {
            try
            {
                await _web.EnsureCoreWebView2Async(await WebHost.GetEnvironmentAsync());
                _web.CoreWebView2.NewWindowRequested += (_, e) => { e.Handled = true; _web.CoreWebView2.Navigate(e.Uri); };
                _web.CoreWebView2.SourceChanged += (_, _) =>
                {
                    var source = _web.CoreWebView2.Source;
                    if (source.Contains("accounts.google.", StringComparison.OrdinalIgnoreCase)) _visitedGoogle = true;
                    else if (_visitedGoogle && source.StartsWith("https://www.youtube.com", StringComparison.OrdinalIgnoreCase)) Close();
                };
                _web.CoreWebView2.Navigate("https://accounts.google.com/ServiceLogin?service=youtube&continue=https%3A%2F%2Fwww.youtube.com%2F");
            }
            catch (Exception ex)
            {
                Content = new TextBlock { Text = $"Impossibile aprire l’accesso: {ex.Message}", Foreground = Brushes.White, Margin = new Thickness(24), TextWrapping = TextWrapping.Wrap };
            }
        };
        Closed += (_, _) => _web.Dispose();
    }
}
