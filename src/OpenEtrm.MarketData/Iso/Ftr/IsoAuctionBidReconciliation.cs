using System.Collections.Immutable;

namespace OpenEtrm.MarketData.Iso.Ftr;

public enum IsoBidReconciliationStatus
{
    ClearedFull = 1,
    ClearedPartial = 2,
    Rejected = 3,
    UnmatchedAward = 4,
}

public sealed record IsoAuctionBidBlockInput(
    Guid BidId,
    string ExternalBidRef,
    Guid SourceNodeId,
    Guid SinkNodeId,
    string TouClassCode,
    IsoFtrRightKind RightKind,
    ExactDecimal BidMw,
    ExactDecimal BidPricePerMw,
    IsoPriceUnitBasis PriceUnitBasis,
    ExactDecimal EstimatedCreditRequired);

public sealed record IsoAwardReconciliationRowInput(
    Guid AwardRowId,
    string ExternalAwardId,
    Guid SourceNodeId,
    Guid SinkNodeId,
    string TouClassCode,
    IsoFtrRightKind RightKind,
    ExactDecimal ClearedMw,
    ExactDecimal ClearingPricePerMw,
    IsoPriceUnitBasis PriceUnitBasis);

public sealed record IsoBidReconciliationLine(
    Guid? BidId,
    string? ExternalBidRef,
    Guid? MatchedAwardRowId,
    string? ExternalAwardId,
    Guid SourceNodeId,
    Guid SinkNodeId,
    string TouClassCode,
    IsoFtrRightKind RightKind,
    IsoBidReconciliationStatus Status,
    ExactDecimal BidMw,
    ExactDecimal ClearedMw,
    ExactDecimal RejectedMw,
    ExactDecimal? BidPricePerMw,
    ExactDecimal? ClearingPricePerMw,
    ExactDecimal? ClearingMarginPerMw,
    IsoPriceUnitBasis PriceUnitBasis,
    ExactDecimal EstimatedCreditRequired);

public sealed record IsoBidPortfolioReconciliation(
    Guid PortfolioId,
    Guid AuctionId,
    ExactDecimal TotalBidMw,
    ExactDecimal TotalClearedMw,
    ExactDecimal TotalRejectedMw,
    ExactDecimal TotalUnmatchedAwardMw,
    ExactDecimal TotalEstimatedCreditRequired,
    ExactDecimal? CreditLimit,
    ExactDecimal? CreditHeadroom,
    int FullClearedCount,
    int PartialClearedCount,
    int RejectedCount,
    int UnmatchedAwardCount,
    ImmutableArray<IsoBidReconciliationLine> Lines);

public static class IsoAuctionBidReconciler
{
    public static IsoBidPortfolioReconciliation Reconcile(
        Guid portfolioId,
        Guid auctionId,
        IReadOnlyList<IsoAuctionBidBlockInput> bids,
        IReadOnlyList<IsoAwardReconciliationRowInput> awards,
        ExactDecimal? creditLimit = null)
    {
        ArgumentNullException.ThrowIfNull(bids);
        ArgumentNullException.ThrowIfNull(awards);

        if (portfolioId == Guid.Empty || auctionId == Guid.Empty)
            throw new MarketDataException("iso_bid_reconciliation", "Supply exact bid portfolio and auction identities.");
        if (creditLimit is { } cl && cl.CompareTo(default) < 0)
            throw new MarketDataException("iso_bid_reconciliation", "Credit limit must be nonnegative.");

        var zero = ExactDecimal.Parse("0");
        var seenBids = new HashSet<Guid>(bids.Count);
        foreach (var b in bids)
        {
            if (b.BidId == Guid.Empty || b.SourceNodeId == Guid.Empty || b.SinkNodeId == Guid.Empty || b.SourceNodeId == b.SinkNodeId)
                throw new MarketDataException("iso_bid_reconciliation", "Each bid block requires distinct source and sink nodes.");
            if (!seenBids.Add(b.BidId))
                throw new MarketDataException("iso_bid_reconciliation", $"Duplicate bid block identity {b.BidId}.");
            if (b.BidMw.CompareTo(zero) <= 0)
                throw new MarketDataException("iso_bid_reconciliation", "Each bid block requires strictly positive bid MW.");
            if (b.EstimatedCreditRequired.CompareTo(zero) < 0)
                throw new MarketDataException("iso_bid_reconciliation", "Estimated bid credit required must be nonnegative.");
        }

        // Index awards by (SourceNodeId, SinkNodeId, TouClassCode, RightKind, PriceUnitBasis) ordered deterministically
        // and consume award MW across matching bids ordered by highest bid price first (ISO merit order), then BidId.
        var remainingAwardMw = new Dictionary<Guid, ExactDecimal>(awards.Count);
        foreach (var a in awards)
        {
            if (a.ClearedMw.CompareTo(zero) <= 0)
                throw new MarketDataException("iso_bid_reconciliation", "Cleared award MW must be strictly positive.");
            if (!remainingAwardMw.TryAdd(a.AwardRowId, a.ClearedMw))
                throw new MarketDataException("iso_bid_reconciliation", $"Duplicate award row identity {a.AwardRowId}.");
        }

        var orderedBids = bids
            .OrderByDescending(b => b.BidPricePerMw)
            .ThenBy(b => b.ExternalBidRef, StringComparer.Ordinal)
            .ThenBy(b => b.BidId)
            .ToArray();

        var lines = ImmutableArray.CreateBuilder<IsoBidReconciliationLine>(bids.Count + awards.Count);
        var totalBidMw = zero;
        var totalClearedMw = zero;
        var totalRejectedMw = zero;
        var totalUnmatchedMw = zero;
        var totalCredit = zero;
        int fullCount = 0, partialCount = 0, rejectedCount = 0, unmatchedCount = 0;

        foreach (var bid in orderedBids)
        {
            totalBidMw += bid.BidMw;
            totalCredit += bid.EstimatedCreditRequired;

            var matchedMw = zero;
            Guid? firstAwardId = null;
            string? firstAwardExt = null;
            ExactDecimal? clearingPrice = null;

            foreach (var award in awards
                .Where(a => a.SourceNodeId == bid.SourceNodeId &&
                            a.SinkNodeId == bid.SinkNodeId &&
                            string.Equals(a.TouClassCode, bid.TouClassCode, StringComparison.OrdinalIgnoreCase) &&
                            a.RightKind == bid.RightKind &&
                            a.PriceUnitBasis == bid.PriceUnitBasis &&
                            bid.BidPricePerMw.CompareTo(a.ClearingPricePerMw) >= 0)
                .OrderBy(a => a.ExternalAwardId, StringComparer.Ordinal)
                .ThenBy(a => a.AwardRowId))
            {
                var avail = remainingAwardMw[award.AwardRowId];
                if (avail.CompareTo(zero) <= 0) continue;
                var needed = bid.BidMw - matchedMw;
                if (needed.CompareTo(zero) <= 0) break;

                var take = avail.CompareTo(needed) <= 0 ? avail : needed;
                remainingAwardMw[award.AwardRowId] = avail - take;
                matchedMw += take;
                firstAwardId ??= award.AwardRowId;
                firstAwardExt ??= award.ExternalAwardId;
                clearingPrice ??= award.ClearingPricePerMw;
            }

            var rejectedMw = bid.BidMw - matchedMw;
            IsoBidReconciliationStatus status;
            if (matchedMw == zero)
            {
                status = IsoBidReconciliationStatus.Rejected;
                rejectedCount++;
            }
            else if (rejectedMw == zero)
            {
                status = IsoBidReconciliationStatus.ClearedFull;
                fullCount++;
            }
            else
            {
                status = IsoBidReconciliationStatus.ClearedPartial;
                partialCount++;
            }

            totalClearedMw += matchedMw;
            totalRejectedMw += rejectedMw;

            ExactDecimal? margin = clearingPrice is { } cp ? bid.BidPricePerMw - cp : null;
            lines.Add(new IsoBidReconciliationLine(
                bid.BidId, bid.ExternalBidRef, firstAwardId, firstAwardExt,
                bid.SourceNodeId, bid.SinkNodeId, bid.TouClassCode, bid.RightKind,
                status, bid.BidMw, matchedMw, rejectedMw,
                bid.BidPricePerMw, clearingPrice, margin,
                bid.PriceUnitBasis, bid.EstimatedCreditRequired));
        }

        foreach (var award in awards.OrderBy(a => a.ExternalAwardId, StringComparer.Ordinal).ThenBy(a => a.AwardRowId))
        {
            var leftover = remainingAwardMw[award.AwardRowId];
            if (leftover.CompareTo(zero) <= 0) continue;
            unmatchedCount++;
            totalUnmatchedMw += leftover;
            lines.Add(new IsoBidReconciliationLine(
                null, null, award.AwardRowId, award.ExternalAwardId,
                award.SourceNodeId, award.SinkNodeId, award.TouClassCode, award.RightKind,
                IsoBidReconciliationStatus.UnmatchedAward, zero, leftover, zero,
                null, award.ClearingPricePerMw, null,
                award.PriceUnitBasis, zero));
        }

        ExactDecimal? headroom = creditLimit is { } limit ? limit - totalCredit : null;

        return new IsoBidPortfolioReconciliation(
            portfolioId, auctionId,
            totalBidMw, totalClearedMw, totalRejectedMw, totalUnmatchedMw,
            totalCredit, creditLimit, headroom,
            fullCount, partialCount, rejectedCount, unmatchedCount,
            lines.ToImmutable());
    }
}
