using DubStudio.Core.Models;

namespace DubStudio.Core.Services;

public record SlotExtendOutcome(
    bool Extended,
    double OldEnd,
    double NewEnd,
    double NeededSpeedAfter);

public static class SlotAutoExtender
{
    /// <summary>
    /// Tự động nới End của câu hiện tại vào khoảng lặng trước câu kế tiếp (giữ nguyên Start)
    /// để giảm ép tốc độ đọc (atempo) và tránh trạng thái overflow không cần thiết.
    /// </summary>
    public static SlotExtendOutcome TryExtendToFit(
        IList<SegmentItem> allSegments,
        SegmentItem target,
        double rawTtsDurationSec,
        double videoDurationSec,
        double minGapToNextSec = 0.12,
        double maxExtraExtendSec = 2.50,
        double comfortSpeedThreshold = 1.05)
    {
        double oldEnd = target.End;
        double currentSlot = Math.Max(0.15, target.End - target.Start);

        if (rawTtsDurationSec <= currentSlot * comfortSpeedThreshold)
        {
            return new SlotExtendOutcome(
                Extended: false,
                OldEnd: oldEnd,
                NewEnd: oldEnd,
                NeededSpeedAfter: rawTtsDurationSec / currentSlot);
        }

        // Tìm câu bắt đầu ngay sau target theo dòng thời gian
        double nextStart = videoDurationSec > 0 ? videoDurationSec : target.End + maxExtraExtendSec;
        foreach (var other in allSegments)
        {
            if (ReferenceEquals(other, target) || other.Id == target.Id)
                continue;

            if (other.Start >= target.End - 0.02 && other.Start < nextStart)
                nextStart = other.Start;
        }

        double maxAllowedByNeighbor = nextStart - minGapToNextSec;
        double maxAllowedByCap = oldEnd + Math.Max(0.1, maxExtraExtendSec);
        double desiredEnd = target.Start + rawTtsDurationSec;

        double newEnd = Math.Min(desiredEnd, Math.Min(maxAllowedByNeighbor, maxAllowedByCap));
        newEnd = Math.Round(newEnd, 3);

        if (newEnd <= oldEnd + 0.05)
        {
            return new SlotExtendOutcome(
                Extended: false,
                OldEnd: oldEnd,
                NewEnd: oldEnd,
                NeededSpeedAfter: rawTtsDurationSec / currentSlot);
        }

        target.End = newEnd;
        double newSlot = Math.Max(0.15, target.End - target.Start);
        return new SlotExtendOutcome(
            Extended: true,
            OldEnd: oldEnd,
            NewEnd: newEnd,
            NeededSpeedAfter: rawTtsDurationSec / newSlot);
    }
}