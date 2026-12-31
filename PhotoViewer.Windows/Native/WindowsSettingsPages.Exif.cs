using System;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PhotoViewer.Core.Design;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.Windows.Native;

internal sealed partial class WindowsSettingsPages
{
    /// <summary>EXIF 页:星级显示与安全写回、显示项排序。</summary>
    /// <returns>页面</returns>
    private UIElement BuildExifPage()
    {
        var items = new WindowsSettingsList(
            _settings.ExifDisplayItems,
            row => BuildExifRow((SettingsViewModel.ExifDisplayItem)row),
            _settings.MoveExifDisplay,
            WindowsWindowMetrics.SettingsListRowHeight);
        _detach.Add(items.Detach);
        var ratingSources = new WindowsSettingsList(
            _settings.RatingSources,
            row => BuildRatingSourceRow((SettingsViewModel.RatingSourceItem)row),
            _settings.MoveRatingSource,
            WindowsWindowMetrics.SettingsListRowHeight);
        _detach.Add(ratingSources.Detach);

        var showRating = NewToggle(_settings.ShowRating, value => _settings.ShowRating = value);
        OnSetting(nameof(SettingsViewModel.ShowRating), () => showRating.IsOn = _settings.ShowRating);
        var safeSetRating = NewToggle(_settings.SafeSetRating, value => _settings.SafeSetRating = value);
        OnSetting(nameof(SettingsViewModel.SafeSetRating), () => safeSetRating.IsOn = _settings.SafeSetRating);
        var autoCreateXmp = NewToggle(_settings.AutoCreateXmpSidecar, value => _settings.AutoCreateXmpSidecar = value);
        OnSetting(nameof(SettingsViewModel.AutoCreateXmpSidecar), () => autoCreateXmp.IsOn = _settings.AutoCreateXmpSidecar);
        var autoCreateCard = WindowsSettingsCard.ToggleRow(
            Strings.Settings.ExifAutoCreateXmp,
            null,
            autoCreateXmp);
        void UpdateAutoCreateEnabled()
        {
            var canEdit = _settings.CanEditAutoCreateXmpSidecar;
            autoCreateXmp.IsEnabled = canEdit;
            autoCreateCard.IsEnabled = canEdit;
        }
        UpdateAutoCreateEnabled();
        OnSetting(nameof(SettingsViewModel.CanEditAutoCreateXmpSidecar), UpdateAutoCreateEnabled);

        var ratingGroup = new StackPanel { Spacing = WindowsWindowMetrics.SettingsCardGap };
        ratingGroup.Children.Add(WindowsSettingsCard.ToggleRow(Strings.Settings.ExifShowRating, null, showRating));
        ratingGroup.Children.Add(WindowsSettingsCard.ToggleRow(
            Strings.Settings.ExifSafeRating,
            Strings.Settings.ExifSafeRatingSubtitle,
            safeSetRating));
        ratingGroup.Children.Add(autoCreateCard);

        return Page(
            Strings.Settings.CategoryExif,
            ratingGroup,
            WindowsSettingsCard.SectionHeader(Strings.Settings.ExifRatingSourcesGroup),
            WindowsSettingsCard.Card(ratingSources, new Thickness(4)),
            WindowsSettingsCard.SectionHeader(Strings.Settings.ExifGroupTitle),
            WindowsSettingsCard.Card(items, new Thickness(4)));
    }

    /// <summary>EXIF 显示行:勾选 + 字段名 + 把手。</summary>
    /// <param name="item">显示项</param>
    /// <returns>行元素</returns>
    private WindowsSettingsRowElement BuildExifRow(SettingsViewModel.ExifDisplayItem item)
    {
        var checkbox = new CheckBox
        {
            IsChecked = item.IsEnabled,
            MinWidth = 0,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
        };
        var updating = false;
        checkbox.Checked += (_, _) =>
        {
            if (!updating)
            {
                item.IsEnabled = true;
            }
        };
        checkbox.Unchecked += (_, _) =>
        {
            if (!updating)
            {
                item.IsEnabled = false;
            }
        };

        var name = WindowsSettingsCard.RowTitle(item.DisplayName);
        name.VerticalAlignment = VerticalAlignment.Center;

        var grid = new Grid
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 12, 0),
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(checkbox);
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);
        var handle = WindowsSettingsCard.DragHandle();
        Grid.SetColumn(handle, 2);
        grid.Children.Add(handle);

        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName != nameof(SettingsViewModel.ExifDisplayItem.IsEnabled))
            {
                return;
            }

            updating = true;
            checkbox.IsChecked = item.IsEnabled;
            updating = false;
        };
        item.PropertyChanged += handler;

        var row = new WindowsSettingsRowElement(() => item.PropertyChanged -= handler);
        row.Children.Add(grid);
        return row;
    }

    /// <summary>星级来源行:勾选 + 来源名 + 可选信息按钮 + 把手。</summary>
    /// <param name="item">来源项</param>
    /// <returns>行元素</returns>
    private WindowsSettingsRowElement BuildRatingSourceRow(SettingsViewModel.RatingSourceItem item)
    {
        var checkbox = new CheckBox
        {
            IsChecked = item.IsEnabled,
            MinWidth = 0,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
        };
        var updating = false;
        checkbox.Checked += (_, _) =>
        {
            if (!updating)
            {
                item.IsEnabled = true;
            }
        };
        checkbox.Unchecked += (_, _) =>
        {
            if (!updating)
            {
                item.IsEnabled = false;
            }
        };

        var name = WindowsSettingsCard.RowTitle(item.DisplayName);
        name.VerticalAlignment = VerticalAlignment.Center;

        var grid = new Grid
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 12, 0),
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(checkbox);
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);
        if (item.HasInfoButton)
        {
            var info = new Button
            {
                Width = 32,
                Height = 32,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(WindowsWindowMetrics.SettingsCardCornerRadius),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0),
                Content = new FontIcon
                {
                    Glyph = WindowsIcons.SettingsInfoGlyph,
                    FontFamily = WindowsIcons.RegularFont,
                    FontSize = 14,
                    Foreground = WindowsSettingsCard.ThemeBrush("TextFillColorSecondaryBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
                Flyout = new Flyout
                {
                    Content = new TextBlock { Text = Strings.Settings.RatingSourceStandardFormats },
                },
            };
            WindowsSettingsCard.ApplySubtleButtonColors(info);
            AutomationProperties.SetName(info, Strings.Settings.RatingSourceStandardFormats);
            Grid.SetColumn(info, 2);
            grid.Children.Add(info);
        }
        var handle = WindowsSettingsCard.DragHandle();
        Grid.SetColumn(handle, item.HasInfoButton ? 3 : 2);
        grid.Children.Add(handle);

        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName != nameof(SettingsViewModel.RatingSourceItem.IsEnabled))
            {
                return;
            }

            updating = true;
            checkbox.IsChecked = item.IsEnabled;
            updating = false;
        };
        item.PropertyChanged += handler;

        var row = new WindowsSettingsRowElement(() => item.PropertyChanged -= handler);
        row.Children.Add(grid);
        return row;
    }
}
