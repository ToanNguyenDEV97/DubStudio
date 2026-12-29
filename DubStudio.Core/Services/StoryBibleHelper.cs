using System.Text;
using System.Text.RegularExpressions;
using DubStudio.Core.Models;

namespace DubStudio.Core.Services;

/// <summary>
/// Bộ phân tích Cốt truyện &amp; Xưng hô toàn kịch bản (Story &amp; Pronoun Bible):
/// - Tự động nhận diện dấu hiệu thể loại phim (Cổ trang / Tiên hiệp / Xuyên không vs Tổng tài / Đô thị hiện đại) ngay từ văn bản gốc.
/// - Trích xuất bản tóm tắt thoại toàn tập (Đầu - Giữa - Cuối kèm nhãn SPEAKER) để AI lập Hồ sơ nhân vật &amp; khóa cứng xưng hô ngay cả khi KHÔNG gửi ảnh.
/// - Sinh System Prompt chuyên sâu cho Lồng tiếng &amp; Thuyết minh phim mượt mà, cấm dịch máy móc "bạn - tôi" sai bối cảnh.
/// </summary>
public static class StoryBibleHelper
{
    private static readonly string[] HistoricalCjkMarkers =
    {
        "师父", "徒弟", "掌柜", "银子", "花轿", "小姐", "公子", "夫人", "将军", "大人",
        "陛下", "皇上", "皇后", "娘娘", "殿下", "王爷", "世子", "郡主", "奴婢", "属下",
        "穿越", "修仙", "宗门", "长老", "掌门", "灵石", "丹药", "大侠", "江湖", "客栈",
        "仁和堂", "济世堂", "药铺", "酒楼", "县城", "娘亲", "阿婆", "相公", "娘子", "本王", "本小姐"
    };

    private static readonly Regex HistoricalEnglishRegex = new(
        @"\b(?:my\s+lady|her\s+ladyship|his\s+lordship|your\s+majesty|your\s+highness|palanquin|general\s+\w+|sect|cultivat\w+|immortal|concubine|emperor|empress|bandits|mansion|clan|young\s+master)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] ModernUrbanMarkers =
    {
        "总裁", "董事长", "公司", "集团", "合同", "离婚", "医院", "警察", "手机", "微信", "转账", "豪车"
    };

    private static readonly Regex ModernEnglishRegex = new(
        @"\b(?:ceo|chairman|billionaire|company|contract|divorce|hospital|police|phone|airport|lawyer)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string DetectGenreHint(IEnumerable<SegmentItem> segments, string? userContextNote = null)
    {
        if (!string.IsNullOrWhiteSpace(userContextNote))
        {
            if (userContextNote.Contains("cổ trang", StringComparison.OrdinalIgnoreCase) ||
                userContextNote.Contains("tiên hiệp", StringComparison.OrdinalIgnoreCase))
            {
                return "Historical";
            }
        }

        int histScore = 0;
        int modScore = 0;

        foreach (var seg in segments.Take(120))
        {
            string txt = seg.OriginalText ?? string.Empty;
            if (txt.Length == 0) continue;

            foreach (var kw in HistoricalCjkMarkers)
            {
                if (txt.Contains(kw, StringComparison.Ordinal))
                    histScore += 2;
            }
            if (HistoricalEnglishRegex.IsMatch(txt))
                histScore += 2;

            // Đơn vị tiền cổ "45两", "10两"
            if (Regex.IsMatch(txt, @"\d+\s*两|[一二三四五六七八九十百千万]+两"))
                histScore += 2;

            foreach (var kw in ModernUrbanMarkers)
            {
                if (txt.Contains(kw, StringComparison.Ordinal))
                    modScore += 2;
            }
            if (ModernEnglishRegex.IsMatch(txt))
                modScore += 2;
        }

        if (histScore >= 3 && histScore > modScore)
            return "Historical";
        if (modScore >= 3 && modScore > histScore)
            return "ModernDrama";
        return "General";
    }

    /// <summary>
    /// Trích lọc tinh gọn toàn bộ kịch bản (tối đa ~42 câu trải đều Đầu - Giữa - Cuối kèm mã SPEAKER)
    /// để AI lập Bảng nhân vật, Giới tính, Bối cảnh và Quy tắc xưng hô chỉ trong ~1 giây trước khi dịch.
    /// </summary>
    public static string BuildFullScriptDigest(IReadOnlyList<SegmentItem> segments, int maxChars = 3200)
    {
        if (segments.Count == 0)
            return string.Empty;

        var valid = segments
            .Where(s => !string.IsNullOrWhiteSpace(s.OriginalText))
            .OrderBy(s => s.Start)
            .ToList();

        if (valid.Count == 0)
            return string.Empty;

        List<SegmentItem> sampled;
        if (valid.Count <= 42)
        {
            sampled = valid;
        }
        else
        {
            sampled = new List<SegmentItem>(44);
            sampled.AddRange(valid.Take(18));
            int midStart = Math.Max(18, (valid.Count / 2) - 6);
            sampled.AddRange(valid.Skip(midStart).Take(12));
            int tailStart = Math.Max(midStart + 12, valid.Count - 12);
            sampled.AddRange(valid.Skip(tailStart));
        }

        var sb = new StringBuilder();
        foreach (var s in sampled)
        {
            string spk = string.IsNullOrWhiteSpace(s.Speaker) ? "" : $"[{s.Speaker}] ";
            string line = $"#{s.Id} ({s.Start:0.0}s) {spk}{s.OriginalText.Trim()}";
            if (sb.Length + line.Length + 2 > maxChars)
                break;
            sb.AppendLine(line);
        }

        return sb.ToString().Trim();
    }

    public static string BuildStoryBibleSystemPrompt(LanguageSpeechSpec spec, string genreHint)
    {
        string genreGuidance = genreHint switch
        {
            "Historical" => "LƯU Ý QUAN TRỌNG: Kịch bản có nhiều dấu hiệu PHIM CỔ TRANG / TIÊN HIỆP / XUYÊN KHÔNG. Nếu sang tiếng Việt, bắt buộc quy định hệ đại từ cổ trang chuẩn (ta - ngươi, huynh - muội/đệ, tiểu thư/công tử - nô tỳ, phu nhân - tướng quân, mẫu thân/mẹ - con, sư phụ - đồ đệ, chưởng quầy...), TUYỆT ĐỐI CẤM dùng 'bạn - tôi' hiện đại.",
            "ModernDrama" => "LƯU Ý: Kịch bản thuộc thể loại PHIM ĐÔ THỊ / TỔNG TÀI HIỆN ĐẠI. Hãy xác định rõ quan hệ (anh - em, chủ tịch/giám đốc - tôi, bố/mẹ - con, cậu - tớ, mày - tao) phù hợp từng cặp nhân vật.",
            _ => "Hãy xác định đúng thời đại (Cổ trang hay Hiện đại), quan hệ vai vế gia đình/xã hội để chọn đại từ xưng hô tự nhiên nhất, tránh dịch máy móc 'bạn - tôi'."
        };

        return $"""
        Bạn là Đạo diễn Lồng tiếng & Biên tập kịch bản phim chuyên nghiệp cho ngôn ngữ {spec.DisplayNameVi}.
        Dựa trên trích đoạn kịch bản toàn tập (và khung hình nếu có) cùng ghi chú người dùng, hãy lập bản HỒ SƠ PHIM & QUY TẮC XƯNG HÔ thật ngắn gọn, súc tích (tối đa 220 từ) gồm đúng 4 mục:
        1. Thể loại & Bối cảnh phim (Cổ trang, Tiên hiệp, Điền viên cổ đại, Ngôn tình hiện đại, hay Review kiến thức...).
        2. Danh sách Nhân vật & Mã SPEAKER (nếu có SPEAKER_00, SPEAKER_01... hãy ghi rõ giới tính Nam/Nữ, vai trò của từng mã).
        3. Bảng khóa cứng Đại từ xưng hô giữa các nhân vật sang {spec.DisplayNameVi} xuyên suốt từ đầu đến cuối. {genreGuidance}
        4. Bảng chuẩn hóa Tên riêng / Địa danh / Thuật ngữ quan trọng (phiên âm Hán-Việt chuẩn nếu là tên người/địa danh cổ trang Trung Quốc).
        Chỉ trả về trực tiếp nội dung Hồ sơ, không chào hỏi giải thích.
        """;
    }

    public static string BuildTranslationSystemPrompt(
        LanguageSpeechSpec spec,
        string? contextNote,
        string genreHint)
    {
        bool isRecapMode = !string.IsNullOrWhiteSpace(contextNote) &&
                           (contextNote.Contains("[CHẾ ĐỘ KỂ CHUYỆN REVIEW]", StringComparison.OrdinalIgnoreCase) ||
                            contextNote.Contains("tóm tắt ngôi thứ 3", StringComparison.OrdinalIgnoreCase));

        string styleRule;
        if (isRecapMode)
        {
            styleRule =
                "1. CHẾ ĐỘ KỂ CHUYỆN REVIEW PHIM NGÔI THỨ 3: Không dịch sát thoại xưng 'tôi - bạn' rời rạc; hãy biên tập thành lời dẫn chuyện tóm tắt diễn biến phim ở ngôi thứ 3 cuốn hút, gay cấn, nối mạch mượt mà từ câu trước sang câu sau như kênh Review phim triệu view.";
        }
        else if (spec.Code == "vi")
        {
            string genreRule = genreHint == "Historical"
                ? " Đây là bối cảnh CỔ TRANG / CỔ ĐẠI: bắt buộc dùng xưng hô & từ vựng cổ trang tự nhiên (ta - ngươi, huynh - muội, tiểu thư - nô tỳ, phu nhân, tướng quân, mẫu thân/mẹ - con, sư phụ, chưởng quầy, ngân lượng...); TUYỆT ĐỐI CẤM dịch '你/我' hay 'you/I' thành 'bạn/tôi'!"
                : " TUYỆT ĐỐI TRÁNH dịch máy móc '你/you' = 'bạn' và '我/I' = 'tôi' trong hội thoại gia đình, tình cảm, cổ trang hoặc xung đột; phải dùng đúng đại từ vai vế (anh - em, mẹ/cha - con, ta - ngươi, cậu - tớ, ông - cháu, mày - tao...) theo Hồ sơ phim.";

            styleRule =
                "1. CHUẨN LỒNG TIẾNG & THUYẾT MINH PHIM VIỆT NAM: Dịch thoát ý, mượt mà, giàu cảm xúc đúng khẩu ngữ diễn viên lồng tiếng thực thụ (không dịch word-by-word ngô nghê). Bám sát Hồ sơ phim, mã người nói (speaker), các câu trước (prev_context) và các câu sắp tới (upcoming_preview) để giữ thống nhất 100% tên riêng & đại từ xưng hô." + genreRule;
        }
        else
        {
            styleRule =
                "1. Dựa vào Hồ sơ phim, mã người nói (speaker), các câu vừa dịch trước đó và các câu sắp tới để giữ mạch thoại tự nhiên, đúng cảm xúc điện ảnh và nhất quán cách xưng hô, tên riêng từ đầu đến cuối.";
        }

        string noResidualCjkRule = ResidualForeignScriptDetector.TargetUsesCjkScript(spec.Code)
            ? ""
            : " TUYỆT ĐỐI KHÔNG để sót bất kỳ chữ Hán / Nhật / Hàn nào chưa dịch; mọi tên người và địa danh phải phiên âm chuẩn xác sang chữ cái của ngôn ngữ đích.";

        return $"""
        Bạn là Đạo diễn biên dịch kịch bản lồng tiếng phim chuyên nghiệp sang {spec.DisplayNameVi}.
        Nguyên tắc bắt buộc:
        {styleRule}
        2. KHỚP THỜI LƯỢNG ĐỌC 2 CHIỀU (min_units .. target_units tính bằng {spec.UnitNameVi}):
        - TUYỆT ĐỐI KHÔNG tóm tắt, cắt bớt mệnh đề hay dồn nội dung của câu sau vào câu trước; mỗi id phải dịch ĐẦY ĐỦ ý tương ứng với đúng original_text của id đó (1 câu gốc có 2-3 vế thì bản dịch cũng giữ đủ 2-3 vế tự nhiên).
        - Giữ độ dài câu nằm trong khoảng từ min_units đến target_units để lời đọc phủ đều khung thời gian, không bị đọc xong quá sớm gây khoảng trống (trừ câu cảm thán ngắn như 'Ừ', 'Được' thì giữ nguyên tự nhiên, không bịa thêm chữ).
        - Chỉ rút gọn mạnh tay khi gap_after_sec < 0.25s để tránh bị tua nhanh.
        3. TỐI ƯU CHO GIỌNG ĐỌC AI (TTS): Không dùng dấu ngoặc kép, không dùng dấu gạch ngang giữa câu, không chèn chú thích trong ngoặc đơn; dùng dấu phẩy ngắt nhịp tự nhiên.{noResidualCjkRule}
        4. Xác định giới tính nhân vật nói câu đó từ Hồ sơ phim hoặc ngữ cảnh và điền trường "gender": "M" (Nam) hoặc "F" (Nữ).
        5. XỬ LÝ LỖI NHẬN DẠNG (ASR/OCR): Dữ liệu gốc có thể bị Whisper nghe nhầm từ đồng âm hoặc bị ngắt nửa câu sang dòng kế tiếp. Hãy đọc liền mạch câu trước và upcoming_preview để suy ra đúng nghĩa gốc theo bối cảnh phim (đặc biệt tên nhân vật và thuật ngữ) thay vì dịch sát từng chữ bị lỗi.
        6. BẮT BUỘC trả về ĐẦY ĐỦ 100% mọi id trong danh sách cần dịch (không gộp id, không bỏ sót id, không dịch lại phần prev_context hay upcoming_preview). Chỉ trả về đúng 1 JSON object hợp lệ:
        {"{"}"items":[{"{"}"id":1,"translated_text":"Lời thoại lồng tiếng tự nhiên","gender":"M"{"}"}]{"}"}
        """;
    }
    public static string BuildProofreadSystemPrompt(
        LanguageSpeechSpec spec,
        string? contextNote,
        string genreHint)
    {
        string genreCheck = genreHint == "Historical"
            ? " Kiểm tra gắt gao xưng hô cổ trang (tuyệt đối sửa ngay mọi chỗ còn sót 'bạn - tôi', từ vựng hiện đại lạc tông)."
            : " Kiểm tra tính nhất quán đại từ xưng hô giữa các nhân vật theo Hồ sơ phim.";

        return $"""
        Bạn là Trưởng ban Biên tập hậu kỳ lồng tiếng phim sang {spec.DisplayNameVi}.
        Nhiệm vụ của bạn là RÀ SOÁT và HIỆU ĐÍNH lại bản dịch nháp (current_translated) dựa trên lời thoại gốc (original_text), Hồ sơ phim và mạch thoại liền kề.
        Quy tắc hiệu đính bắt buộc:
        1. Đối chiếu original_text với current_translated: phát hiện và sửa triệt để các câu dịch sai nghĩa, hiểu nhầm thành ngữ, sót chữ ngoại ngữ, câu bị dịch máy móc word-by-word hoặc bị ngắt ý cụt ngủn.{genreCheck}
        2. Chuẩn hóa văn nói lồng tiếng tự nhiên, giàu cảm xúc, trôi chảy khi đọc bằng giọng AI (không dấu ngoặc kép, không gạch ngang giữa câu, không chú thích trong ngoặc đơn).
        3. Đảm bảo độ dài câu sau khi sửa vẫn gọn gàng xấp xỉ hoặc nhỏ hơn target_units ({spec.UnitNameVi}).
        4. Câu nào đã chính xác và tự nhiên thì giữ nguyên nội dung, KHÔNG tự ý bịa thêm thông tin không có trong bản gốc.
        5. CHỈ trả về đúng 1 JSON object hợp lệ chứa ĐẦY ĐỦ các id đầu vào:
        {"{"}"items":[{"{"}"id":1,"translated_text":"Bản đã hiệu đính"{"}"}]{"}"}
        """;
    }

}
