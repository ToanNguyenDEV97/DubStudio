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
    private double _outlineWidth = 2.0;
    private string _outlineColorHex = "#000000";
    private bool _isBilingual;
    private bool _bilingualOriginalOnTop;
    private string _secondaryTextColorHex = "#CBD5E1";
    private string _animationMode = "None";
    private string _highlightColorHex = "#FACC15";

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

    public double OutlineWidth
    {
        get => _outlineWidth;
        set => SetProperty(ref _outlineWidth, value);
    }

    public string OutlineColorHex
    {
        get => _outlineColorHex;
        set => SetProperty(ref _outlineColorHex, value);
    }

    public bool IsBilingual
    {
        get => _isBilingual;
        set => SetProperty(ref _isBilingual, value);
    }

    public bool BilingualOriginalOnTop
    {
        get => _bilingualOriginalOnTop;
        set => SetProperty(ref _bilingualOriginalOnTop, value);
    }

    public string SecondaryTextColorHex
    {
        get => _secondaryTextColorHex;
        set => SetProperty(ref _secondaryTextColorHex, value);
    }

    /// <summary>"None" | "PopIn" | "Karaoke" | "KaraokePop"</summary>
    public string AnimationMode
    {
        get => _animationMode;
        set => SetProperty(ref _animationMode, string.IsNullOrWhiteSpace(value) ? "None" : value);
    }

    /// <summary>Màu chữ nhấn sáng khi chạy hiệu ứng Karaoke theo nhịp giọng đọc.</summary>
    public string HighlightColorHex
    {
        get => _highlightColorHex;
        set => SetProperty(ref _highlightColorHex, string.IsNullOrWhiteSpace(value) ? "#FACC15" : value);
    }
}
