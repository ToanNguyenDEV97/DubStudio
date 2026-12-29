using DubStudio.Core.Models;

namespace DubStudio.Core.Services;

public record SlotExtendOutcome(
    bool Extended,
    double OldEnd,
    double NewEnd,
    double NeededSpeedAfter,
    double OldStart = 0.0,
    double NewStart = 0.0);

public static class SlotAutoExtender
{
    /// <summary>
    /// Tự động nới khung thời gian thông minh 2 chiều (Bidirectional Smart Fit):
    /// 1. Ưu tiên nới End về phía sau vào khoảng lặng trước câu kế tiếp.
    /// 2. Nếu vẫn còn hơi chật, mượn thêm tối đa 0.24s khoảng lặng phía trước Start (không chạm câu trước)
    ///    để giảm ép tốc độ đọc (atempo) và hạn chế tối đa trạng thái tràn khung (overflow).
    /// </summary>
    public static SlotExtendOutcome TryExtendToFit(
        IList<SegmentItem> allSegments,
        SegmentItem target,
        double rawTtsDurationSec,
        double videoDurationSec,
        double minGapToNextSec = 0.16,
        double maxExtraExtendSec = 2.50,
        double comfortSpeedThreshold = 1.05,
        double maxLeadInBorrowSec = 0.24)
    {
        double oldStart = target.Start;
        double oldEnd = target.End;
        double currentSlot = Math.Max(0.15, oldEnd - oldStart);

        if (rawTtsDurationSec <= currentSlot * comfortSpeedThreshold)
        {
            return new SlotExtendOutcome(
                Extended: false,
                OldEnd: oldEnd,
                NewEnd: oldEnd,
                NeededSpeedAfter: rawTtsDurationSec / currentSlot,
                OldStart: oldStart,
                NewStart: oldStart);
        }

        // 1. Nới End về phía sau (tôn trọng câu kế tiếp)
        double nextStart = videoDurationSec > 0 ? videoDurationSec : oldEnd + maxExtraExtendSec;
        double prevEnd = 0.0;

        foreach (var other in allSegments)
        {
            if (ReferenceEquals(other, target) || other.Id == target.Id)
                continue;

            if (other.Start >= oldEnd - 0.02 && other.Start < nextStart)
                nextStart = other.Start;

            if (other.End <= oldStart + 0.02 && other.End > prevEnd)
                prevEnd = other.End;
        }

        double maxAllowedEndByNeighbor = nextStart - minGapToNextSec;
        double maxAllowedEndByCap = oldEnd + Math.Max(0.1, maxExtraExtendSec);
        double desiredEnd = oldStart + rawTtsDurationSec;

        double newEnd = Math.Round(Math.Min(desiredEnd, Math.Min(maxAllowedEndByNeighbor, maxAllowedEndByCap)), 3);
        if (newEnd < oldEnd)
            newEnd = oldEnd;

        // 2. Nếu sau khi nới đuôi vẫn chưa đủ thoải mái, mượn nhẹ tối đa 0.24s khoảng lặng đầu câu
        double newStart = oldStart;
        double slotAfterTail = Math.Max(0.15, newEnd - newStart);
        if (maxLeadInBorrowSec > 0.01 && rawTtsDurationSec > slotAfterTail * comfortSpeedThreshold)
        {
            double minAllowedStartByNeighbor = prevEnd > 0.001 ? prevEnd + minGapToNextSec : 0.0;
            double minAllowedStartByCap = Math.Max(0.0, oldStart - maxLeadInBorrowSec);
            double minAllowedStart = Math.Max(minAllowedStartByNeighbor, minAllowedStartByCap);

            double neededLeadSec = rawTtsDurationSec - slotAfterTail;
            double candidateStart = Math.Round(Math.Max(minAllowedStart, oldStart - neededLeadSec), 3);
            if (oldStart - candidateStart >= 0.04)
                newStart = candidateStart;
        }

        bool changedEnd = newEnd >= oldEnd + 0.04;
        bool changedStart = oldStart - newStart >= 0.04;

        if (!changedEnd && !changedStart)
        {
            return new SlotExtendOutcome(
                Extended: false,
                OldEnd: oldEnd,
                NewEnd: oldEnd,
                NeededSpeedAfter: rawTtsDurationSec / currentSlot,
                OldStart: oldStart,
                NewStart: oldStart);
        }

        if (changedStart) target.Start = newStart;
        if (changedEnd) target.End = newEnd;

        double finalSlot = Math.Max(0.15, target.End - target.Start);
        return new SlotExtendOutcome(
            Extended: true,
            OldEnd: oldEnd,
            NewEnd: target.End,
            NeededSpeedAfter: rawTtsDurationSec / finalSlot,
            OldStart: oldStart,
            NewStart: target.Start);
    }
}
