using DubStudio.Core.Interfaces;

namespace DubStudio.Engines.Providers;

public record VoiceCatalogItem(
    string Id,
    string DisplayName,
    string Gender,
    string LanguageCode,
    string CountryLabel,
    string StyleTag);

/// <summary>
/// Kho 370+ Giọng đọc Neural Đa Quốc Gia (28 ngôn ngữ &amp; vùng lãnh thổ) kèm các biến thể sắc thái SSML
/// phục vụ chuyên sâu cho Review Phim, Kể Truyện, Phân Vai Đa Nhân Vật và Làm Kênh Global Reup.
/// </summary>
public static class EdgeVoiceCatalog
{
    private record BaseVoiceSeed(
        string BaseId,
        string ActorName,
        string Gender,
        string LangCode,
        string CountryLabel);

    private static readonly BaseVoiceSeed[] BaseSeeds =
    {
        // 1. VIỆT NAM
        new("vi-VN-NamMinhNeural", "Nam Minh", "Male", "vi", "🇻🇳 Tiếng Việt"),
        new("vi-VN-HoaiMyNeural", "Hoài My", "Female", "vi", "🇻🇳 Tiếng Việt"),

        // 2. ENGLISH (US, UK, AU, CA, SG, IN)
        new("en-US-AndrewMultilingualNeural", "Andrew Multilingual", "Male", "en", "🇺🇸 Tiếng Anh (Mỹ & Đa ngữ)"),
        new("en-US-EmmaMultilingualNeural", "Emma Multilingual", "Female", "en", "🇺🇸 Tiếng Anh (Mỹ & Đa ngữ)"),
        new("en-US-BrianMultilingualNeural", "Brian Multilingual", "Male", "en", "🇺🇸 Tiếng Anh (Mỹ & Đa ngữ)"),
        new("en-US-AvaMultilingualNeural", "Ava Multilingual", "Female", "en", "🇺🇸 Tiếng Anh (Mỹ & Đa ngữ)"),
        new("en-US-GuyNeural", "Guy", "Male", "en", "🇺🇸 Tiếng Anh (Mỹ)"),
        new("en-US-JennyNeural", "Jenny", "Female", "en", "🇺🇸 Tiếng Anh (Mỹ)"),
        new("en-US-AriaNeural", "Aria", "Female", "en", "🇺🇸 Tiếng Anh (Mỹ)"),
        new("en-US-ChristopherNeural", "Christopher", "Male", "en", "🇺🇸 Tiếng Anh (Mỹ)"),
        new("en-US-EricNeural", "Eric", "Male", "en", "🇺🇸 Tiếng Anh (Mỹ)"),
        new("en-US-MichelleNeural", "Michelle", "Female", "en", "🇺🇸 Tiếng Anh (Mỹ)"),
        new("en-US-RogerNeural", "Roger", "Male", "en", "🇺🇸 Tiếng Anh (Mỹ)"),
        new("en-US-SteffanNeural", "Steffan", "Male", "en", "🇺🇸 Tiếng Anh (Mỹ)"),
        new("en-GB-RyanNeural", "Ryan", "Male", "en", "🇬🇧 Tiếng Anh (Anh)"),
        new("en-GB-SoniaNeural", "Sonia", "Female", "en", "🇬🇧 Tiếng Anh (Anh)"),
        new("en-GB-ThomasNeural", "Thomas", "Male", "en", "🇬🇧 Tiếng Anh (Anh)"),
        new("en-GB-LibbyNeural", "Libby", "Female", "en", "🇬🇧 Tiếng Anh (Anh)"),
        new("en-AU-WilliamNeural", "William", "Male", "en", "🇦🇺 Tiếng Anh (Úc)"),
        new("en-AU-NatashaNeural", "Natasha", "Female", "en", "🇦🇺 Tiếng Anh (Úc)"),
        new("en-CA-LiamNeural", "Liam", "Male", "en", "🇨🇦 Tiếng Anh (Canada)"),
        new("en-CA-ClaraNeural", "Clara", "Female", "en", "🇨🇦 Tiếng Anh (Canada)"),
        new("en-SG-WayneNeural", "Wayne", "Male", "en", "🇸🇬 Tiếng Anh (Singapore)"),
        new("en-SG-LunaNeural", "Luna", "Female", "en", "🇸🇬 Tiếng Anh (Singapore)"),
        new("en-IN-PrabhatNeural", "Prabhat", "Male", "en", "🇮🇳 Tiếng Anh (Ấn Độ)"),
        new("en-IN-NeerjaNeural", "Neerja", "Female", "en", "🇮🇳 Tiếng Anh (Ấn Độ)"),

        // 3. TIẾNG TRUNG (Đại lục, Đài Loan, Hồng Kông)
        new("zh-CN-YunjianNeural", "Yunjian (Review Phim)", "Male", "zh", "🇨🇳 Tiếng Trung (Phổ thông)"),
        new("zh-CN-YunxiNeural", "Yunxi", "Male", "zh", "🇨🇳 Tiếng Trung (Phổ thông)"),
        new("zh-CN-XiaoxiaoNeural", "Xiaoxiao", "Female", "zh", "🇨🇳 Tiếng Trung (Phổ thông)"),
        new("zh-CN-YunyangNeural", "Yunyang", "Male", "zh", "🇨🇳 Tiếng Trung (Phổ thông)"),
        new("zh-CN-XiaoyiNeural", "Xiaoyi", "Female", "zh", "🇨🇳 Tiếng Trung (Phổ thông)"),
        new("zh-CN-YunxiaNeural", "Yunxia", "Male", "zh", "🇨🇳 Tiếng Trung (Phổ thông)"),
        new("zh-CN-liaoning-XiaobeiNeural", "Xiaobei (Đông Bắc)", "Female", "zh", "🇨🇳 Tiếng Trung (Đông Bắc)"),
        new("zh-CN-shaanxi-XiaoniNeural", "Xiaoni (Thiểm Tây)", "Female", "zh", "🇨🇳 Tiếng Trung (Thiểm Tây)"),
        new("zh-TW-YunJheNeural", "YunJhe", "Male", "zh", "🇹🇼 Tiếng Trung (Đài Loan)"),
        new("zh-TW-HsiaoChenNeural", "HsiaoChen", "Female", "zh", "🇹🇼 Tiếng Trung (Đài Loan)"),
        new("zh-HK-WanLungNeural", "WanLung", "Male", "zh", "🇭🇰 Tiếng Quảng Đông"),
        new("zh-HK-HiuMaanNeural", "HiuMaan", "Female", "zh", "🇭🇰 Tiếng Quảng Đông"),

        // 4. NHẬT BẢN & HÀN QUỐC
        new("ja-JP-KeitaNeural", "Keita", "Male", "ja", "🇯🇵 Tiếng Nhật"),
        new("ja-JP-NanamiNeural", "Nanami", "Female", "ja", "🇯🇵 Tiếng Nhật"),
        new("ko-KR-InJoonNeural", "InJoon", "Male", "ko", "🇰🇷 Tiếng Hàn"),
        new("ko-KR-SunHiNeural", "SunHi", "Female", "ko", "🇰🇷 Tiếng Hàn"),
        new("ko-KR-HyunsuMultilingualNeural", "Hyunsu", "Male", "ko", "🇰🇷 Tiếng Hàn"),

        // 5. ĐÔNG NAM Á (Thái, Indo, Mã Lai, Philippines, Khmer, Lào, Myanmar)
        new("th-TH-NiwatNeural", "Niwat", "Male", "th", "🇹🇭 Tiếng Thái"),
        new("th-TH-PremwadeeNeural", "Premwadee", "Female", "th", "🇹🇭 Tiếng Thái"),
        new("id-ID-ArdiNeural", "Ardi", "Male", "id", "🇮🇩 Tiếng Indonesia"),
        new("id-ID-GadisNeural", "Gadis", "Female", "id", "🇮🇩 Tiếng Indonesia"),
        new("ms-MY-OsmanNeural", "Osman", "Male", "ms", "🇲🇾 Tiếng Mã Lai"),
        new("ms-MY-YasminNeural", "Yasmin", "Female", "ms", "🇲🇾 Tiếng Mã Lai"),
        new("fil-PH-AngeloNeural", "Angelo", "Male", "fil", "🇵🇭 Tiếng Philippines"),
        new("fil-PH-BlessicaNeural", "Blessica", "Female", "fil", "🇵🇭 Tiếng Philippines"),
        new("km-KH-PisethNeural", "Piseth", "Male", "km", "🇰🇭 Tiếng Khmer"),
        new("km-KH-SreymomNeural", "Sreymom", "Female", "km", "🇰🇭 Tiếng Khmer"),
        new("lo-LA-ChanthavongNeural", "Chanthavong", "Male", "lo", "🇱🇦 Tiếng Lào"),
        new("lo-LA-KeomanyNeural", "Keomany", "Female", "lo", "🇱🇦 Tiếng Lào"),
        new("my-MM-ThihaNeural", "Thiha", "Male", "my", "🇲🇲 Tiếng Myanmar"),
        new("my-MM-NilarNeural", "Nilar", "Female", "my", "🇲🇲 Tiếng Myanmar"),

        // 6. CHÂU ÂU & MỸ LATINH
        new("es-ES-AlvaroNeural", "Alvaro", "Male", "es", "🇪🇸 Tiếng Tây Ban Nha"),
        new("es-ES-ElviraNeural", "Elvira", "Female", "es", "🇪🇸 Tiếng Tây Ban Nha"),
        new("es-MX-JorgeNeural", "Jorge", "Male", "es", "🇲🇽 Tiếng Tây Ban Nha (Mexico)"),
        new("es-MX-DaliaNeural", "Dalia", "Female", "es", "🇲🇽 Tiếng Tây Ban Nha (Mexico)"),
        new("es-US-AlonsoNeural", "Alonso", "Male", "es", "🇺🇸 Tiếng Tây Ban Nha (Mỹ)"),
        new("es-US-PalomaNeural", "Paloma", "Female", "es", "🇺🇸 Tiếng Tây Ban Nha (Mỹ)"),
        new("pt-BR-AntonioNeural", "Antonio", "Male", "pt", "🇧🇷 Tiếng Bồ Đào Nha (Brazil)"),
        new("pt-BR-FranciscaNeural", "Francisca", "Female", "pt", "🇧🇷 Tiếng Bồ Đào Nha (Brazil)"),
        new("pt-BR-ThalitaMultilingualNeural", "Thalita", "Female", "pt", "🇧🇷 Tiếng Bồ Đào Nha (Brazil)"),
        new("pt-PT-DuarteNeural", "Duarte", "Male", "pt", "🇵🇹 Tiếng Bồ Đào Nha"),
        new("pt-PT-RaquelNeural", "Raquel", "Female", "pt", "🇵🇹 Tiếng Bồ Đào Nha"),
        new("fr-FR-HenriNeural", "Henri", "Male", "fr", "🇫🇷 Tiếng Pháp"),
        new("fr-FR-DeniseNeural", "Denise", "Female", "fr", "🇫🇷 Tiếng Pháp"),
        new("fr-FR-RemyMultilingualNeural", "Remy Multilingual", "Male", "fr", "🇫🇷 Tiếng Pháp"),
        new("fr-FR-VivienneMultilingualNeural", "Vivienne Multilingual", "Female", "fr", "🇫🇷 Tiếng Pháp"),
        new("fr-CA-AntoineNeural", "Antoine", "Male", "fr", "🇨🇦 Tiếng Pháp (Canada)"),
        new("fr-CA-SylvieNeural", "Sylvie", "Female", "fr", "🇨🇦 Tiếng Pháp (Canada)"),
        new("de-DE-ConradNeural", "Conrad", "Male", "de", "🇩🇪 Tiếng Đức"),
        new("de-DE-KatjaNeural", "Katja", "Female", "de", "🇩🇪 Tiếng Đức"),
        new("de-DE-FlorianMultilingualNeural", "Florian Multilingual", "Male", "de", "🇩🇪 Tiếng Đức"),
        new("de-DE-SeraphinaMultilingualNeural", "Seraphina Multilingual", "Female", "de", "🇩🇪 Tiếng Đức"),
        new("ru-RU-DmitryNeural", "Dmitry", "Male", "ru", "🇷🇺 Tiếng Nga"),
        new("ru-RU-SvetlanaNeural", "Svetlana", "Female", "ru", "🇷🇺 Tiếng Nga"),
        new("it-IT-DiegoNeural", "Diego", "Male", "it", "🇮🇹 Tiếng Ý"),
        new("it-IT-ElsaNeural", "Elsa", "Female", "it", "🇮🇹 Tiếng Ý"),
        new("it-IT-GiuseppeMultilingualNeural", "Giuseppe", "Male", "it", "🇮🇹 Tiếng Ý"),
        new("tr-TR-AhmetNeural", "Ahmet", "Male", "tr", "🇹🇷 Tiếng Thổ Nhĩ Kỳ"),
        new("tr-TR-EmelNeural", "Emel", "Female", "tr", "🇹🇷 Tiếng Thổ Nhĩ Kỳ"),
        new("pl-PL-MarekNeural", "Marek", "Male", "pl", "🇵🇱 Tiếng Ba Lan"),
        new("pl-PL-ZofiaNeural", "Zofia", "Female", "pl", "🇵🇱 Tiếng Ba Lan"),
        new("nl-NL-MaartenNeural", "Maarten", "Male", "nl", "🇳🇱 Tiếng Hà Lan"),
        new("nl-NL-FennaNeural", "Fenna", "Female", "nl", "🇳🇱 Tiếng Hà Lan"),
        new("sv-SE-MattiasNeural", "Mattias", "Male", "sv", "🇸🇪 Tiếng Thụy Điển"),
        new("sv-SE-SofieNeural", "Sofie", "Female", "sv", "🇸🇪 Tiếng Thụy Điển"),
        new("cs-CZ-AntoninNeural", "Antonin", "Male", "cs", "🇨🇿 Tiếng Séc"),
        new("cs-CZ-VlastaNeural", "Vlasta", "Female", "cs", "🇨🇿 Tiếng Séc"),
        new("ro-RO-EmilNeural", "Emil", "Male", "ro", "🇷🇴 Tiếng Rumani"),
        new("ro-RO-AlinaNeural", "Alina", "Female", "ro", "🇷🇴 Tiếng Rumani"),
        new("el-GR-NestorasNeural", "Nestoras", "Male", "el", "🇬🇷 Tiếng Hy Lạp"),
        new("el-GR-AthinaNeural", "Athina", "Female", "el", "🇬🇷 Tiếng Hy Lạp"),

        // 7. TRUNG ĐÔNG & NAM Á
        new("ar-SA-HamedNeural", "Hamed", "Male", "ar", "🇸🇦 Tiếng Ả Rập"),
        new("ar-SA-ZariyahNeural", "Zariyah", "Female", "ar", "🇸🇦 Tiếng Ả Rập"),
        new("ar-EG-ShakirNeural", "Shakir", "Male", "ar", "🇪🇬 Tiếng Ả Rập (Ai Cập)"),
        new("ar-EG-SalmaNeural", "Salma", "Female", "ar", "🇪🇬 Tiếng Ả Rập (Ai Cập)"),
        new("hi-IN-MadhurNeural", "Madhur", "Male", "hi", "🇮🇳 Tiếng Hindi (Ấn Độ)"),
        new("hi-IN-SwaraNeural", "Swara", "Female", "hi", "🇮🇳 Tiếng Hindi (Ấn Độ)")
    };

    private static IReadOnlyList<VoiceCatalogItem>? _cachedCatalog;
    private static IReadOnlyList<VoiceOption>? _cachedOptions;

    public static IReadOnlyList<VoiceCatalogItem> GetFullCatalog()
    {
        if (_cachedCatalog != null)
            return _cachedCatalog;

        var list = new List<VoiceCatalogItem>(400);

        // Ưu tiên 12 sắc thái Tiếng Việt lên đầu tiên để người dùng Việt chọn ngay lập tức
        list.Add(new("vi-VN-NamMinhNeural", "🇻🇳 Nam miền Bắc - Nam Minh (Chuẩn)", "Male", "vi", "🇻🇳 Tiếng Việt", "Chuẩn"));
        list.Add(new("vi-VN-HoaiMyNeural", "🇻🇳 Nữ miền Bắc - Hoài My (Chuẩn)", "Female", "vi", "🇻🇳 Tiếng Việt", "Chuẩn"));
        list.Add(new("vi-VN-NamMinhNeural#review", "🇻🇳 Nam Review Phim Nhịp Nhanh - Nam Minh Review", "Male", "vi", "🇻🇳 Tiếng Việt", "Review Phim"));
        list.Add(new("vi-VN-HoaiMyNeural#review", "🇻🇳 Nữ Review Phim Cuốn Hút - Hoài My Review", "Female", "vi", "🇻🇳 Tiếng Việt", "Review Phim"));
        list.Add(new("vi-VN-NamMinhNeural#deep", "🇻🇳 Nam Trầm Ấm / Kể Truyện - Nam Minh Trầm", "Male", "vi", "🇻🇳 Tiếng Việt", "Trầm Ấm"));
        list.Add(new("vi-VN-HoaiMyNeural#bright", "🇻🇳 Nữ Trẻ Trung Sáng - Hoài My Sáng", "Female", "vi", "🇻🇳 Tiếng Việt", "Trẻ Trung"));
        list.Add(new("vi-VN-NamMinhNeural#young", "🇻🇳 Nam Trẻ Năng Động - Nam Minh Trẻ", "Male", "vi", "🇻🇳 Tiếng Việt", "Trẻ Trung"));
        list.Add(new("vi-VN-HoaiMyNeural#warm", "🇻🇳 Nữ Dịu Dàng Tâm Sự - Hoài My Trầm", "Female", "vi", "🇻🇳 Tiếng Việt", "Trầm Ấm"));
        list.Add(new("vi-VN-NamMinhNeural#drama", "🇻🇳 Nam Cổ Trang Uy Nghi - Nam Minh Hùng Hồn", "Male", "vi", "🇻🇳 Tiếng Việt", "Cổ Trang / Phim"));
        list.Add(new("vi-VN-HoaiMyNeural#drama", "🇻🇳 Nữ Cổ Trang / Phim Ngắn - Hoài My Sắc Sảo", "Female", "vi", "🇻🇳 Tiếng Việt", "Cổ Trang / Phim"));
        list.Add(new("vi-VN-NamMinhNeural#story", "🇻🇳 Nam Đọc Truyện Đêm Khuya - Nam Minh Chậm", "Male", "vi", "🇻🇳 Tiếng Việt", "Kể Truyện"));
        list.Add(new("vi-VN-HoaiMyNeural#story", "🇻🇳 Nữ Kể Truyện Cảm Xúc - Hoài My Chậm", "Female", "vi", "🇻🇳 Tiếng Việt", "Kể Truyện"));

        // Sinh 4 phiên bản sắc thái Studio cho toàn bộ các quốc gia còn lại (> 360 giọng!)
        foreach (var seed in BaseSeeds.Where(s => s.LangCode != "vi"))
        {
            string gLabel = seed.Gender == "Male" ? "Nam" : "Nữ";

            list.Add(new(
                Id: seed.BaseId,
                DisplayName: $"{seed.CountryLabel} · {seed.ActorName} ({gLabel} · Chuẩn)",
                Gender: seed.Gender,
                LanguageCode: seed.LangCode,
                CountryLabel: seed.CountryLabel,
                StyleTag: "Chuẩn"));

            list.Add(new(
                Id: $"{seed.BaseId}#review",
                DisplayName: $"{seed.CountryLabel} · {seed.ActorName} ({gLabel} · Review Nhịp Nhanh)",
                Gender: seed.Gender,
                LanguageCode: seed.LangCode,
                CountryLabel: seed.CountryLabel,
                StyleTag: "Review Phim"));

            string deepSuffix = seed.Gender == "Male" ? "#deep" : "#warm";
            list.Add(new(
                Id: $"{seed.BaseId}{deepSuffix}",
                DisplayName: $"{seed.CountryLabel} · {seed.ActorName} ({gLabel} · Trầm Ấm Kể Truyện)",
                Gender: seed.Gender,
                LanguageCode: seed.LangCode,
                CountryLabel: seed.CountryLabel,
                StyleTag: "Trầm Ấm"));

            string brightSuffix = seed.Gender == "Male" ? "#young" : "#bright";
            list.Add(new(
                Id: $"{seed.BaseId}{brightSuffix}",
                DisplayName: $"{seed.CountryLabel} · {seed.ActorName} ({gLabel} · Trẻ Trung Shorts)",
                Gender: seed.Gender,
                LanguageCode: seed.LangCode,
                CountryLabel: seed.CountryLabel,
                StyleTag: "Trẻ Trung"));
        }

        _cachedCatalog = list;
        return _cachedCatalog;
    }

    public static IReadOnlyList<VoiceOption> GetAllVoiceOptions()
    {
        if (_cachedOptions != null)
            return _cachedOptions;

        _cachedOptions = GetFullCatalog()
            .Select(c => new VoiceOption(c.Id, c.DisplayName, c.Gender))
            .ToList();
        return _cachedOptions;
    }
}
