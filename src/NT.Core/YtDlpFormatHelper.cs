using System.Text.RegularExpressions;

namespace NT.Core;

/// <summary>
/// Helper for formatting yt-dlp arguments, quality tiers, audio-only extraction,
/// and determining FFmpeg prerequisites.
/// </summary>
public static class YtDlpFormatHelper
{
    public const string QualityBest = "best";
    public const string Quality1080 = "1080";
    public const string Quality720 = "720";
    public const string Quality480 = "480";
    public const string QualityM4a = "m4a";
    public const string QualityMp3 = "mp3";

    public sealed record FormatOptions(
        string QualityKey,
        string FormatString,
        bool IsExtractAudioMp3,
        bool IsAudioOnly,
        string TargetExtension,
        bool RequiresFfmpeg);

    /// <summary>
    /// Normalizes a quality string or extracts quality hints from URL fragments/queries.
    /// </summary>
    public static string NormalizeQuality(string? quality, string? rawUrl)
    {
        if (!string.IsNullOrWhiteSpace(quality))
        {
            var q = quality.Trim().ToLowerInvariant();
            if (q is "mp3" or "audio-mp3" or "audio_mp3" or ".mp3") return QualityMp3;
            if (q is "m4a" or "audio-m4a" or "audio_m4a" or ".m4a" or "audio") return QualityM4a;
            if (q is "480" or "480p") return Quality480;
            if (q is "720" or "720p") return Quality720;
            if (q is "1080" or "1080p") return Quality1080;
            if (q is "best" or "max" or "2160" or "4k" or "1440") return QualityBest;
        }

        if (!string.IsNullOrWhiteSpace(rawUrl))
        {
            if (rawUrl.Contains("#mp3", StringComparison.OrdinalIgnoreCase) ||
                rawUrl.Contains("quality=mp3", StringComparison.OrdinalIgnoreCase))
                return QualityMp3;

            if (rawUrl.Contains("#audio", StringComparison.OrdinalIgnoreCase) ||
                rawUrl.Contains("quality=audio", StringComparison.OrdinalIgnoreCase) ||
                rawUrl.Contains("#m4a", StringComparison.OrdinalIgnoreCase) ||
                rawUrl.Contains("quality=m4a", StringComparison.OrdinalIgnoreCase))
                return QualityM4a;

            if (rawUrl.Contains("quality=480", StringComparison.OrdinalIgnoreCase) ||
                rawUrl.Contains("#480", StringComparison.OrdinalIgnoreCase))
                return Quality480;

            if (rawUrl.Contains("quality=720", StringComparison.OrdinalIgnoreCase) ||
                rawUrl.Contains("#720", StringComparison.OrdinalIgnoreCase))
                return Quality720;

            if (rawUrl.Contains("quality=1080", StringComparison.OrdinalIgnoreCase) ||
                rawUrl.Contains("#1080", StringComparison.OrdinalIgnoreCase))
                return Quality1080;
        }

        return QualityBest;
    }

    /// <summary>
    /// Computes full format parameters, output extension, and whether FFmpeg is required.
    /// </summary>
    public static FormatOptions GetFormatOptions(string? quality, string? rawUrl)
    {
        var norm = NormalizeQuality(quality, rawUrl);
        return norm switch
        {
            QualityMp3 => new FormatOptions(
                QualityKey: QualityMp3,
                FormatString: "bestaudio/best",
                IsExtractAudioMp3: true,
                IsAudioOnly: true,
                TargetExtension: ".mp3",
                RequiresFfmpeg: true),

            QualityM4a => new FormatOptions(
                QualityKey: QualityM4a,
                FormatString: "bestaudio[ext=m4a]/bestaudio/best",
                IsExtractAudioMp3: false,
                IsAudioOnly: true,
                TargetExtension: ".m4a",
                RequiresFfmpeg: false),

            Quality480 => new FormatOptions(
                QualityKey: Quality480,
                FormatString: "bestvideo[height<=480][ext=mp4]+bestaudio[ext=m4a]/bestvideo[height<=480]+bestaudio/best[height<=480]/best",
                IsExtractAudioMp3: false,
                IsAudioOnly: false,
                TargetExtension: ".mp4",
                RequiresFfmpeg: false),

            Quality720 => new FormatOptions(
                QualityKey: Quality720,
                FormatString: "bestvideo[height<=720][ext=mp4]+bestaudio[ext=m4a]/bestvideo[height<=720]+bestaudio/best[height<=720]/best",
                IsExtractAudioMp3: false,
                IsAudioOnly: false,
                TargetExtension: ".mp4",
                RequiresFfmpeg: false),

            Quality1080 => new FormatOptions(
                QualityKey: Quality1080,
                FormatString: "bestvideo[height<=1080][ext=mp4]+bestaudio[ext=m4a]/bestvideo[height<=1080]+bestaudio/best[height<=1080]/best",
                IsExtractAudioMp3: false,
                IsAudioOnly: false,
                TargetExtension: ".mp4",
                RequiresFfmpeg: true),

            _ => new FormatOptions(
                QualityKey: QualityBest,
                FormatString: "bestvideo[ext=mp4]+bestaudio[ext=m4a]/bestvideo+bestaudio/best[ext=mp4]/best",
                IsExtractAudioMp3: false,
                IsAudioOnly: false,
                TargetExtension: ".mp4",
                RequiresFfmpeg: true),
        };
    }

    /// <summary>
    /// Builds the exact argument list passed to yt-dlp.
    /// </summary>
    public static List<string> BuildArguments(
        FormatOptions options,
        string targetUrl,
        string outputFile,
        string? ffmpegPath = null)
    {
        var args = new List<string>
        {
            "--no-playlist",
            "--newline"
        };

        if (!string.IsNullOrEmpty(ffmpegPath))
        {
            var ffmpegDir = Path.GetDirectoryName(ffmpegPath);
            if (!string.IsNullOrEmpty(ffmpegDir))
            {
                args.Add("--ffmpeg-location");
                args.Add(ffmpegDir);
            }
        }

        if (options.IsExtractAudioMp3)
        {
            args.Add("-x");
            args.Add("--audio-format");
            args.Add("mp3");
            args.Add("-f");
            args.Add(options.FormatString);
        }
        else if (options.IsAudioOnly)
        {
            args.Add("-f");
            args.Add(options.FormatString);
        }
        else
        {
            args.Add("-f");
            args.Add(options.FormatString);
            args.Add("--merge-output-format");
            args.Add("mp4");
        }

        args.Add("-o");
        args.Add(outputFile);

        int hashIdx = targetUrl.IndexOf('#');
        var cleanUrl = hashIdx >= 0 ? targetUrl.Substring(0, hashIdx) : targetUrl;
        args.Add(cleanUrl);

        return args;
    }
}
