// Copyright (c) Richasy. All rights reserved.

using Richasy.CalligraphyCatelog.Contracts;

namespace Richasy.CalligraphyCatelog.Core.Harvesting;

/// <summary>
/// Automatically plans protocol-compliant scaling and ordered scroll/page slices
/// that satisfy Rodel.Reader's pixel budgets and mobile/NativeAOT decode bounds.
/// </summary>
public static class PageSegmentPlanner
{
    private const int DefaultTargetHeight = 1620;
    private const int PreferredMaxSliceWidth = 1800;
    private const int PreferredMaxSliceHeight = 2200;
    private const int MultiAssetSinglePageMaxWidth = 3600;
    private const int MultiAssetSinglePageMaxHeight = 3600;

    public static (int? TargetHeight, IReadOnlyList<CopybookPageSegment> Segments) PlanSegments(
        int refWidth,
        int refHeight,
        CopybookCropRect? cropRect,
        int? preferredTargetHeight,
        string readingDirection,
        int startPageNumber,
        bool keepSinglePageWhenWithinBounds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(startPageNumber, 1);

        var workingWidth = cropRect?.W ?? refWidth;
        var workingHeight = cropRect?.H ?? refHeight;
        if (workingWidth <= 0 || workingHeight <= 0)
        {
            throw new InvalidDataException($"Invalid working dimensions ({workingWidth}x{workingHeight}).");
        }

        int? targetHeight = preferredTargetHeight;
        if (!targetHeight.HasValue)
        {
            var isHorizontalScroll = workingWidth > workingHeight * 1.6;
            if (isHorizontalScroll && workingHeight > DefaultTargetHeight)
            {
                targetHeight = DefaultTargetHeight;
            }
            else if ((long)workingWidth * workingHeight > RecipeValidator.MaxScaledPixels
                || workingWidth > RecipeValidator.MaxPageDimension
                || workingHeight > RecipeValidator.MaxPageDimension)
            {
                var scaleByPixels = Math.Sqrt((double)(RecipeValidator.MaxScaledPixels - 1_000_000L) / ((long)workingWidth * workingHeight));
                var scaleByWidth = (double)(RecipeValidator.MaxPageDimension - 64) / workingWidth;
                var scaleByHeight = (double)(RecipeValidator.MaxPageDimension - 64) / workingHeight;
                var factor = Math.Min(scaleByPixels, Math.Min(scaleByWidth, scaleByHeight));
                targetHeight = Math.Max(1, (int)Math.Floor(workingHeight * factor));
            }
        }

        // Ensure chosen targetHeight stays within MaxScaledPixels even for ultra-wide scrolls.
        var (scaledWidth, scaledHeight) = ComputeSafeScaledDimensions(workingWidth, workingHeight, ref targetHeight);

        var segments = new List<CopybookPageSegment>();
        var isVerticalRtl = !string.Equals(readingDirection, "horizontal-ltr", StringComparison.OrdinalIgnoreCase);

        var maxSingleWidth = keepSinglePageWhenWithinBounds ? MultiAssetSinglePageMaxWidth : PreferredMaxSliceWidth;
        var maxSingleHeight = keepSinglePageWhenWithinBounds ? MultiAssetSinglePageMaxHeight : PreferredMaxSliceHeight;

        if (scaledWidth <= maxSingleWidth && scaledHeight <= maxSingleHeight)
        {
            segments.Add(new CopybookPageSegment
            {
                Id = $"p{startPageNumber:D3}",
                X = 0,
                Y = 0,
                W = scaledWidth,
                H = scaledHeight,
            });
            return (targetHeight, segments);
        }

        // Horizontal scroll segmentation: slice along X; tall hanging scroll: slice along Y.
        if (scaledWidth >= scaledHeight)
        {
            var sliceCount = Math.Max(1, (int)Math.Ceiling(scaledWidth / (double)PreferredMaxSliceWidth));
            var baseWidth = scaledWidth / sliceCount;
            var remainder = scaledWidth % sliceCount;

            var widths = new int[sliceCount];
            for (var i = 0; i < sliceCount; i++)
            {
                widths[i] = baseWidth + (i < remainder ? 1 : 0);
            }

            if (isVerticalRtl)
            {
                var rightEdge = scaledWidth;
                for (var i = 0; i < sliceCount; i++)
                {
                    var w = widths[i];
                    var x = rightEdge - w;
                    segments.Add(new CopybookPageSegment
                    {
                        Id = $"p{startPageNumber + i:D3}",
                        X = x,
                        Y = 0,
                        W = w,
                        H = scaledHeight,
                    });
                    rightEdge = x;
                }
            }
            else
            {
                var leftEdge = 0;
                for (var i = 0; i < sliceCount; i++)
                {
                    var w = widths[i];
                    segments.Add(new CopybookPageSegment
                    {
                        Id = $"p{startPageNumber + i:D3}",
                        X = leftEdge,
                        Y = 0,
                        W = w,
                        H = scaledHeight,
                    });
                    leftEdge += w;
                }
            }
        }
        else
        {
            var sliceCount = Math.Max(1, (int)Math.Ceiling(scaledHeight / (double)PreferredMaxSliceHeight));
            var baseHeight = scaledHeight / sliceCount;
            var remainder = scaledHeight % sliceCount;
            var topEdge = 0;
            for (var i = 0; i < sliceCount; i++)
            {
                var h = baseHeight + (i < remainder ? 1 : 0);
                segments.Add(new CopybookPageSegment
                {
                    Id = $"p{startPageNumber + i:D3}",
                    X = 0,
                    Y = topEdge,
                    W = scaledWidth,
                    H = h,
                });
                topEdge += h;
            }
        }

        return (targetHeight, segments);
    }

    private static (int Width, int Height) ComputeSafeScaledDimensions(int workingWidth, int workingHeight, ref int? targetHeight)
    {
        var candidateHeight = targetHeight ?? workingHeight;
        while (candidateHeight > 1)
        {
            var candidateWidth = candidateHeight == workingHeight
                ? workingWidth
                : Math.Max(1, (int)Math.Round(workingWidth * ((double)candidateHeight / workingHeight), MidpointRounding.AwayFromZero));

            if ((long)candidateWidth * candidateHeight <= RecipeValidator.MaxScaledPixels
                && candidateWidth <= RecipeValidator.MaxPageDimension * 8
                && candidateHeight <= RecipeValidator.MaxPageDimension)
            {
                targetHeight = candidateHeight == workingHeight ? null : candidateHeight;
                return (candidateWidth, candidateHeight);
            }

            candidateHeight = (int)Math.Floor(candidateHeight * 0.85);
        }

        return RecipeValidator.ComputeScaledDimensions(workingWidth, workingHeight, targetHeight);
    }
}
