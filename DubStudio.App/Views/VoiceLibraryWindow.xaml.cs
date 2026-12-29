using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DubStudio.App.Audio;
using DubStudio.Core.Models;
using DubStudio.Core.Services;
using DubStudio.Engines.Providers;
using Microsoft.Win32;

namespace DubStudio.App.Views;

public partial class VoiceLibraryWindow : Window
{
    public sealed class VoiceRowVm
    {
        public required VoiceCatalogItem Item { get; init; }
        public required bool IsFavorite { get; init; }
        public string Id => Item.Id;
        public string DisplayName => Item.DisplayName;
        public string StyleTag => Item.StyleTag;
        public string StarIcon => IsFavorite ? "★" : "☆";
        public Brush StarColor => IsFavorite
            ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F5D06B"))
            : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#686876"));
        public string SubInfo =>
            $"{(Item.Gender == "Male" ? "♂ Nam" : "♀ Nữ")}  ·  Mã giọng: {Item.Id}";
    }

    public sealed class CloneProfileRowVm
    {
        public required SavedClonedVoiceProfile Profile { get; init; }
        public string TitleLine =>
            $"🧬 {Profile.DisplayName}  ({(Profile.Gender == "Female" ? "♀ Nữ" : "♂ Nam")} · {Profile.EngineProtocol})";
        public string DetailLine =>
            $"Mẫu: {Path.GetFileName(Profile.SampleAudioPath)}  |  Lời mẫu: {(string.IsNullOrWhiteSpace(Profile.SampleTranscript) ? "(chưa nhập)" : Profile.SampleTranscript)}";
    }

    private readonly AppConfig _config;
    private readonly WorkspaceService _workspaceService;
    private readonly string _targetLang;
    private readonly EdgeNativeTtsProvider _edgePreviewTts = new();
    private readonly FlyleafAudioPlayer _previewPlayer = new();
    private CancellationTokenSource? _previewCts;
    private string _selectedSamplePath = string.Empty;
    private bool _suppressFilter;

    public string? SelectedVoiceId { get; private set; }
    public bool TtsConfigChanged { get; private set; }

    public VoiceLibraryWindow(
        AppConfig config,
        WorkspaceService workspaceService,
        string? currentVoiceId,
        string? currentTargetLang)
    {
        InitializeComponent();
        _config = config;
        _workspaceService = workspaceService;
        _targetLang = TranslationBudgetHelper.NormalizeLangCode(currentTargetLang);
        SelectedVoiceId = currentVoiceId;

        _config.FavoriteVoiceIds ??= new List<string>();
        _config.SavedClonedVoices ??= new List<SavedClonedVoiceProfile>();

        PopulateCountryFilter();
        RefreshCatalogList(currentVoiceId);
        RefreshActiveTtsEngineBanner();
        RefreshSavedClonesList();

        TxtCloneTranscript.GotFocus += (_, _) =>
        {
            if (TxtCloneTranscript.Text.StartsWith("Nhập lời thoại", StringComparison.OrdinalIgnoreCase))
                TxtCloneTranscript.Text = string.Empty;
        };

        Closed += (_, _) =>
        {
            try { _previewCts?.Cancel(); _previewCts?.Dispose(); } catch { }
            try { _previewPlayer.Stop(); _previewPlayer.Dispose(); } catch { }
        };
    }

    private void PopulateCountryFilter()
    {
        _suppressFilter = true;
        CmbCountryFilter.Items.Clear();

        var allVoices = EdgeVoiceCatalog.GetFullCatalog();
        CmbCountryFilter.Items.Add(new ComboBoxItem
        {
            Tag = "All",
            Content = $"🌐 Tất cả quốc gia ({allVoices.Count} giọng)",
            IsSelected = true
        });
        CmbCountryFilter.Items.Add(new ComboBoxItem
        {
            Tag = "Favorites",
            Content = $"⭐ Đã ghim yêu thích ({_config.FavoriteVoiceIds.Count})"
        });

        foreach (var country in allVoices.Select(v => v.CountryLabel).Distinct())
        {
            int count = allVoices.Count(v => v.CountryLabel == country);
            CmbCountryFilter.Items.Add(new ComboBoxItem
            {
                Tag = $"Country:{country}",
                Content = $"{country} ({count})"
            });
        }
        _suppressFilter = false;
    }

    private void RefreshCatalogList(string? highlightVoiceId = null)
    {
        if (ListCatalogVoices == null) return;

        string q = (TxtSearchVoice?.Text ?? string.Empty).Trim();
        string countryTag = (CmbCountryFilter?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "All";
        string genderTag = (CmbGenderFilter?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "All";
        string styleTag = (CmbStyleFilter?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "All";

        var favSet = new HashSet<string>(_config.FavoriteVoiceIds, StringComparer.OrdinalIgnoreCase);
        IEnumerable<VoiceCatalogItem> query = EdgeVoiceCatalog.GetFullCatalog();

        if (countryTag == "Favorites")
            query = query.Where(v => favSet.Contains(v.Id));
        else if (countryTag.StartsWith("Country:", StringComparison.Ordinal))
        {
            string targetCountry = countryTag["Country:".Length..];
            query = query.Where(v => string.Equals(v.CountryLabel, targetCountry, StringComparison.Ordinal));
        }

        if (genderTag != "All")
            query = query.Where(v => string.Equals(v.Gender, genderTag, StringComparison.OrdinalIgnoreCase));

        if (styleTag != "All")
            query = query.Where(v => string.Equals(v.StyleTag, styleTag, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(q))
        {
            query = query.Where(v =>
                v.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                v.Id.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                v.CountryLabel.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                v.StyleTag.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        // Đưa Giọng yêu thích ⭐ và Ngôn ngữ đích hiện tại của dự án lên đầu tiên
        var rows = query
            .OrderByDescending(v => favSet.Contains(v.Id))
            .ThenByDescending(v => string.Equals(v.LanguageCode, _targetLang, StringComparison.OrdinalIgnoreCase))
            .Select(v => new VoiceRowVm
            {
                Item = v,
                IsFavorite = favSet.Contains(v.Id)
            })
            .ToList();

        ListCatalogVoices.ItemsSource = rows;

        string? wantId = highlightVoiceId ?? SelectedVoiceId;
        if (!string.IsNullOrWhiteSpace(wantId))
        {
            var match = rows.FirstOrDefault(r => string.Equals(r.Id, wantId, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                ListCatalogVoices.SelectedItem = match;
                ListCatalogVoices.ScrollIntoView(match);
            }
        }

        if (ListCatalogVoices.SelectedItem == null && rows.Count > 0)
            ListCatalogVoices.SelectedIndex = 0;

        if (TxtFooterStatus != null)
            TxtFooterStatus.Text = $"•  Đang hiển thị {rows.Count} giọng phù hợp (⭐ Đã ghim {_config.FavoriteVoiceIds.Count} giọng yêu thích).";
    }

    private void VoiceFilter_Changed(object sender, EventArgs e)
    {
        if (_suppressFilter || !IsLoaded) return;
        RefreshCatalogList();
    }

    private void VoiceTab_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || PanelCatalogTab == null || PanelClonedTab == null) return;
        bool showCatalog = TabVoicesCatalog.IsChecked == true;
        PanelCatalogTab.Visibility = showCatalog ? Visibility.Visible : Visibility.Collapsed;
        PanelClonedTab.Visibility = showCatalog ? Visibility.Collapsed : Visibility.Visible;
        BtnConfirmVoice.Visibility = showCatalog ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BtnToggleFavoriteVoice_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is not VoiceRowVm vm) return;

        var existing = _config.FavoriteVoiceIds.FirstOrDefault(x => string.Equals(x, vm.Id, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
            _config.FavoriteVoiceIds.Remove(existing);
        else
            _config.FavoriteVoiceIds.Add(vm.Id);

        _workspaceService.SaveConfig(_config);

        if (CmbCountryFilter.Items.Count > 1 && CmbCountryFilter.Items[1] is ComboBoxItem favItem)
            favItem.Content = $"⭐ Đã ghim yêu thích ({_config.FavoriteVoiceIds.Count})";

        RefreshCatalogList(vm.Id);
    }

    private static string GetPreviewSentenceForLang(string langCode) => (langCode ?? "vi").ToLowerInvariant() switch
    {
        "vi" => "Xin chào các bạn, đây là giọng thuyết minh mẫu trên phần mềm DubStudio.",
        "en" => "Welcome back! Nobody expected what happened next in this scene.",
        "zh" => "大家好，欢迎来到今天的影视解说，接下来的反转绝对让你意想不到。",
        "ja" => "皆さんこんにちは、本日の映画レビューへようこそ。",
        "ko" => "안녕하세요 여러분, 오늘 영화 리뷰 채널에 오신 것을 환영합니다.",
        "th" => "สวัสดีทุกคน ยินดีต้อนรับสู่ช่องรีวิวภาพยนตร์ของเราในวันนี้",
        "id" => "Halo semuanya, selamat datang kembali di ulasan film seru hari ini.",
        "ms" => "Hai semua, selamat kembali ke ulasan filem menarik hari ini.",
        "fil" => " Kumusta sa lahat, narito ang pinakamagandang bahagi ng kwento ngayon.",
        "es" => "Hola a todos, nadie esperaba lo que sucedió justo después de este momento.",
        "pt" => "Olá a todos, bem-vindos a mais um resumo de filme incrível no canal.",
        "fr" => "Bonjour à tous, personne ne s'attendait à ce retournement de situation.",
        "de" => "Hallo zusammen, niemand hätte gedacht, was gleich als Nächstes passiert.",
        "ru" => "Всем привет, никто не ожидал того, что произошло в следующей сцене.",
        "it" => "Ciao a tutti, benvenuti in questo nuovo riassunto cinematografico.",
        "ar" => "مرحباً بالجميع، لم يتوقع أحد ما حدث في هذا المشهد المثير.",
        "hi" => "नमस्कार दोस्तों, आज की फिल्म कहानी में आगे जो हुआ वह चौंकाने वाला है।",
        "tr" => "Herkese merhaba, bu sahneden sonra yaşananları kimse beklemiyordu.",
        _ => "Hello everyone, welcome to DubStudio neural voice preview."
    };

    private async void BtnPreviewCatalogVoice_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is not VoiceRowVm vm) return;

        try { _previewCts?.Cancel(); _previewCts?.Dispose(); } catch { }
        _previewPlayer.Stop();

        _previewCts = new CancellationTokenSource();
        var ct = _previewCts.Token;

        var cacheDir = Path.Combine(_workspaceService.AppDataRoot, "cache", "voice_previews");
        Directory.CreateDirectory(cacheDir);
        string safeId = vm.Id.Replace('#', '_').Replace(':', '_');
        string samplePath = Path.Combine(cacheDir, $"edge_{safeId}.mp3");

        var btn = sender as Button;
        if (btn != null) { btn.Content = "⏳..."; btn.IsEnabled = false; }

        try
        {
            if (!File.Exists(samplePath) || new FileInfo(samplePath).Length < 512)
            {
                string sentence = GetPreviewSentenceForLang(vm.Item.LanguageCode);
                await _edgePreviewTts.SynthesizeToFileAsync(sentence, vm.Id, samplePath, ct);
            }

            if (!ct.IsCancellationRequested && File.Exists(samplePath))
            {
                _previewPlayer.PlayFile(samplePath, volume: 1.0);
                TxtFooterStatus.Text = $"🔊 Đang phát mẫu giọng: {vm.DisplayName}";
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            TxtFooterStatus.Text = $"⚠ Không tải được mẫu giọng: {ex.Message}";
        }
        finally
        {
            if (btn != null) { btn.Content = "▶ Nghe mẫu"; btn.IsEnabled = true; }
        }
    }

    private void BtnQuickPickCatalogVoice_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is not VoiceRowVm vm) return;
        CommitEdgeCatalogSelection(vm.Id);
    }

    private void ListCatalogVoices_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ListCatalogVoices.SelectedItem is VoiceRowVm vm)
            CommitEdgeCatalogSelection(vm.Id);
    }

    private void BtnConfirmVoice_Click(object sender, RoutedEventArgs e)
    {
        if (ListCatalogVoices.SelectedItem is VoiceRowVm vm)
            CommitEdgeCatalogSelection(vm.Id);
    }

    private void CommitEdgeCatalogSelection(string voiceId)
    {
        _previewPlayer.Stop();
        if (!string.Equals(_config.TtsProviderType, "EdgeCli", StringComparison.OrdinalIgnoreCase))
        {
            _config.TtsProviderType = "EdgeCli";
            _workspaceService.SaveConfig(_config);
            TtsConfigChanged = true;
        }

        SelectedVoiceId = voiceId;
        DialogResult = true;
        Close();
    }

    // =========================================================================
    // TAB 2: PRESET CLOUD TTS & THƯ VIỆN GIỌNG CLONE CỦA KÊNH
    // =========================================================================
    private void RefreshActiveTtsEngineBanner()
    {
        if (TxtActiveTtsEngineInfo == null) return;
        TxtActiveTtsEngineInfo.Text = (_config.TtsProviderType ?? "EdgeCli") switch
        {
            "VieNeuSidecar" => $"VieNeu-TTS v3 Offline ({_config.VieNeuProfile}) {(string.IsNullOrWhiteSpace(_config.LocalTtsRefAudioPath) ? "" : $"· Đang Clone: {Path.GetFileName(_config.LocalTtsRefAudioPath)}")}",
            "LocalHttp" => $"Cloud / Local API ({_config.LocalTtsProtocol} · {_config.LocalTtsEndpoint})",
            _ => $"Kho 370+ Giọng Edge Neural Đa Quốc Gia (Miễn phí 0đ)"
        };
    }

    private void RefreshSavedClonesList()
    {
        if (ListSavedClones == null) return;
        _config.SavedClonedVoices ??= new List<SavedClonedVoiceProfile>();
        ListSavedClones.ItemsSource = _config.SavedClonedVoices
            .Select(p => new CloneProfileRowVm { Profile = p })
            .ToList();
    }

    private void BtnPresetOpenAiTts_Click(object sender, RoutedEventArgs e)
    {
        _config.TtsProviderType = "LocalHttp";
        _config.LocalTtsProtocol = "OpenAiCompatible";
        _config.LocalTtsEndpoint = "https://api.openai.com/v1/audio/speech";
        _config.LocalTtsModel = "tts-1";
        _config.LocalTtsVoice = "onyx";

        if (string.IsNullOrWhiteSpace(_config.LocalTtsApiKey) && !string.IsNullOrWhiteSpace(_config.OpenAiApiKey) &&
            (_config.OpenAiBaseUrl ?? "").Contains("api.openai.com", StringComparison.OrdinalIgnoreCase))
        {
            _config.LocalTtsApiKey = _config.OpenAiApiKey.Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        }

        _workspaceService.SaveConfig(_config);
        TtsConfigChanged = true;
        SelectedVoiceId = "onyx";
        RefreshActiveTtsEngineBanner();

        MessageBox.Show(
            "Đã chuyển sang preset OpenAI Cloud Audio TTS (danh sách giọng Alloy, Onyx, Nova, Shimmer, Echo, Fable đã sẵn sàng ở Bước 3)!\n\n" +
            (string.IsNullOrWhiteSpace(_config.LocalTtsApiKey)
                ? "Lưu ý: Hãy mở Cài đặt AI → tab Giọng đọc (TTS) để dán OpenAI API Key (sk-...) trước khi chạy."
                : "Đã tự động lấy sẵn OpenAI API Key từ hồ sơ của bạn."),
            "Đã kích hoạt OpenAI Audio TTS",
            MessageBoxButton.OK,
            MessageBoxImage.Information);

        DialogResult = true;
        Close();
    }

    private void BtnSwitchBackEdgeFree_Click(object sender, RoutedEventArgs e)
    {
        _config.TtsProviderType = "EdgeCli";
        _workspaceService.SaveConfig(_config);
        TtsConfigChanged = true;
        RefreshActiveTtsEngineBanner();
        TabVoicesCatalog.IsChecked = true;
        TxtFooterStatus.Text = "✓ Đã chuyển về Kho 370+ Giọng Edge Neural Miễn phí.";
    }

    private void BtnBrowseCloneSample_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Chọn tệp âm thanh mẫu giọng đọc rõ nét (6–12 giây)",
            Filter = "Tệp âm thanh (*.wav;*.mp3;*.m4a;*.flac)|*.wav;*.mp3;*.m4a;*.flac|Tất cả tệp (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) != true) return;
        CopySampleIntoCloneBank(dlg.FileName, transcriptHint: null);
    }

    private void BtnRecordCloneSampleMic_Click(object sender, RoutedEventArgs e)
    {
        _previewPlayer.Stop();
        var bankDir = Path.Combine(_workspaceService.AppDataRoot, "cloned_voices");
        Directory.CreateDirectory(bankDir);
        string tempSample = Path.Combine(bankDir, $"mic_clone_{DateTime.Now:yyyyMMdd_HHmmss}.wav");

        var micDlg = new MicRecordWindow(tempSample) { Owner = this };
        if (micDlg.ShowDialog() == true && File.Exists(micDlg.SavedWavPath))
        {
            _selectedSamplePath = micDlg.SavedWavPath;
            TxtCloneSamplePath.Text = _selectedSamplePath;
            if (!string.IsNullOrWhiteSpace(micDlg.RecordedScriptText))
                TxtCloneTranscript.Text = micDlg.RecordedScriptText;

            TxtFooterStatus.Text = $"✓ Đã thu xong mẫu giọng Clone ({micDlg.RecordedDurationSec:0.1}s)! Bấm '➕ Lưu vào Thư viện Clone' để lưu.";
        }
    }

    private void CopySampleIntoCloneBank(string sourceAudioPath, string? transcriptHint)
    {
        try
        {
            var bankDir = Path.Combine(_workspaceService.AppDataRoot, "cloned_voices");
            Directory.CreateDirectory(bankDir);

            string ext = Path.GetExtension(sourceAudioPath);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".wav";
            string dest = Path.Combine(bankDir, $"sample_{DateTime.Now:yyyyMMdd_HHmmss}{ext}");
            File.Copy(sourceAudioPath, dest, overwrite: true);

            _selectedSamplePath = dest;
            TxtCloneSamplePath.Text = dest;
            if (!string.IsNullOrWhiteSpace(transcriptHint))
                TxtCloneTranscript.Text = transcriptHint;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể sao chép tệp mẫu giọng:\n{ex.Message}", "Lỗi tệp mẫu", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnSaveCloneProfile_Click(object sender, RoutedEventArgs e)
    {
        string name = TxtCloneName.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show("Hãy đặt tên cho Hồ sơ Giọng Clone (ví dụ: Giọng Chủ Kênh Review).", "Thiếu tên giọng", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (string.IsNullOrWhiteSpace(_selectedSamplePath) || !File.Exists(_selectedSamplePath))
        {
            MessageBox.Show("Hãy chọn tệp âm thanh mẫu (.wav/.mp3) hoặc bấm '🎙 Thu mẫu 8s bằng Mic' trước khi lưu.", "Thiếu âm thanh mẫu", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string transcript = TxtCloneTranscript.Text.Trim();
        if (transcript.StartsWith("Nhập lời thoại", StringComparison.OrdinalIgnoreCase))
            transcript = string.Empty;

        string gender = (CmbCloneGender.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Male";
        string engine = (CmbCloneEngine.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "VieNeuSidecar";

        var profile = new SavedClonedVoiceProfile
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            DisplayName = name,
            Gender = gender,
            SampleAudioPath = _selectedSamplePath,
            SampleTranscript = transcript,
            EngineProtocol = engine
        };

        _config.SavedClonedVoices.Insert(0, profile);
        _workspaceService.SaveConfig(_config);
        TtsConfigChanged = true;
        RefreshSavedClonesList();

        TxtFooterStatus.Text = $"✓ Đã lưu hồ sơ '{name}' vào Thư viện Giọng Clone của kênh! Bấm '✓ Kích hoạt' để dùng ngay.";
    }

    private void BtnPreviewCloneSample_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CloneProfileRowVm vm) return;
        if (!File.Exists(vm.Profile.SampleAudioPath))
        {
            MessageBox.Show("Không tìm thấy tệp âm thanh mẫu trên ổ đĩa.", "Thiếu tệp mẫu", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_previewPlayer.IsPlaying)
        {
            _previewPlayer.Stop();
            return;
        }

        _previewPlayer.PlayFile(vm.Profile.SampleAudioPath, volume: 1.0);
        TxtFooterStatus.Text = $"🔊 Đang phát tệp mẫu gốc của '{vm.Profile.DisplayName}'";
    }

    private void BtnActivateCloneProfile_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CloneProfileRowVm vm) return;
        var p = vm.Profile;

        if (!File.Exists(p.SampleAudioPath))
        {
            MessageBox.Show("Tệp âm thanh mẫu của hồ sơ này không còn tồn tại. Hãy tạo hồ sơ mới.", "Thiếu tệp mẫu", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _previewPlayer.Stop();
        _config.LocalTtsRefAudioPath = p.SampleAudioPath;
        _config.LocalTtsRefText = p.SampleTranscript;

        if (string.Equals(p.EngineProtocol, "VieNeuSidecar", StringComparison.OrdinalIgnoreCase))
        {
            _config.TtsProviderType = "VieNeuSidecar";
            SelectedVoiceId = p.Gender == "Female" ? "Đoan Trang" : "Phạm Tuyên";
        }
        else
        {
            _config.TtsProviderType = "LocalHttp";
            _config.LocalTtsProtocol = p.EngineProtocol;
            if (_config.LocalTtsEndpoint.Contains("api.openai.com", StringComparison.OrdinalIgnoreCase))
                _config.LocalTtsEndpoint = p.EngineProtocol == "FishSpeech"
                    ? "http://127.0.0.1:8080/v1/tts"
                    : "http://127.0.0.1:8000/tts";
            SelectedVoiceId = $"clone:{p.Id}";
        }

        _workspaceService.SaveConfig(_config);
        TtsConfigChanged = true;
        DialogResult = true;
        Close();
    }

    private void BtnDeleteCloneProfile_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CloneProfileRowVm vm) return;
        _config.SavedClonedVoices.Remove(vm.Profile);
        _workspaceService.SaveConfig(_config);
        TtsConfigChanged = true;
        RefreshSavedClonesList();
        TxtFooterStatus.Text = $"•  Đã xóa hồ sơ Giọng Clone '{vm.Profile.DisplayName}'.";
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        _previewPlayer.Stop();
        DialogResult = false;
        Close();
    }
}
