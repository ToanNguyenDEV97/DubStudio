using CommunityToolkit.Mvvm.ComponentModel;

namespace DubStudio.Core.Models;

public class SubtitleStyle : ObservableObject
{
    private bool _isVisible = true;
    private string _fontFamilyName = "Segoe UI";
    private double _fontSize = 20;
    private bool _isBold = true;
    private string _textColorHex = "#FFFFFF";
    private string _backgroundColorHex = "#000000";
    private double _backgroundOpacity = 0.72;
    private double _bottomMargin = 22;

    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }

    public string FontFamilyName
    {
        get => _fontFamilyName;
        set => SetProperty(ref _fontFamilyName, value);
    }

    public double FontSize
    {
        get => _fontSize;
        set => SetProperty(ref _fontSize, value);
    }

    public bool IsBold
    {
        get => _isBold;
        set => SetProperty(ref _isBold, value);
    }

    public string TextColorHex
    {
        get => _textColorHex;
        set => SetProperty(ref _textColorHex, value);
    }

    public string BackgroundColorHex
    {
        get => _backgroundColorHex;
        set => SetProperty(ref _backgroundColorHex, value);
    }

    public double BackgroundOpacity
    {
        get => _backgroundOpacity;
        set => SetProperty(ref _backgroundOpacity, value);
    }

    public double BottomMargin
    {
        get => _bottomMargin;
        set => SetProperty(ref _bottomMargin, value);
    }
}
