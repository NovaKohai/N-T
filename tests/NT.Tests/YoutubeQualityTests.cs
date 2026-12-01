using NT.Core;

namespace NT.Tests;

public static class YoutubeQualityTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static void Run()
    {
        // 1. Quality Normalization
        Check(YtDlpFormatHelper.NormalizeQuality("mp3", null) == YtDlpFormatHelper.QualityMp3, "Normalize 'mp3'");
        Check(YtDlpFormatHelper.NormalizeQuality(".mp3", null) == YtDlpFormatHelper.QualityMp3, "Normalize '.mp3'");
        Check(YtDlpFormatHelper.NormalizeQuality("audio", null) == YtDlpFormatHelper.QualityM4a, "Normalize 'audio'");
        Check(YtDlpFormatHelper.NormalizeQuality("m4a", null) == YtDlpFormatHelper.QualityM4a, "Normalize 'm4a'");
        Check(YtDlpFormatHelper.NormalizeQuality("1080p", null) == YtDlpFormatHelper.Quality1080, "Normalize '1080p'");
        Check(YtDlpFormatHelper.NormalizeQuality("720p", null) == YtDlpFormatHelper.Quality720, "Normalize '720p'");
        Check(YtDlpFormatHelper.NormalizeQuality("480p", null) == YtDlpFormatHelper.Quality480, "Normalize '480p'");
        Check(YtDlpFormatHelper.NormalizeQuality("best", null) == YtDlpFormatHelper.QualityBest, "Normalize 'best'");
        Check(YtDlpFormatHelper.NormalizeQuality("4k", null) == YtDlpFormatHelper.QualityBest, "Normalize '4k'");

        // 2. URL Query / Fragment Fallback
        Check(YtDlpFormatHelper.NormalizeQuality(null, "https://youtube.com/watch?v=test#mp3") == YtDlpFormatHelper.QualityMp3, "URL fragment #mp3");
        Check(YtDlpFormatHelper.NormalizeQuality(null, "https://youtube.com/watch?v=test#audio") == YtDlpFormatHelper.QualityM4a, "URL fragment #audio");
        Check(YtDlpFormatHelper.NormalizeQuality(null, "https://youtube.com/watch?v=test?quality=1080") == YtDlpFormatHelper.Quality1080, "URL query 1080");
        Check(YtDlpFormatHelper.NormalizeQuality(null, "https://youtube.com/watch?v=test?quality=720") == YtDlpFormatHelper.Quality720, "URL query 720");
        Check(YtDlpFormatHelper.NormalizeQuality(null, "https://youtube.com/watch?v=test?quality=480") == YtDlpFormatHelper.Quality480, "URL query 480");

        // 3. Format Options & Fallback Chains
        var mp3Opts = YtDlpFormatHelper.GetFormatOptions(YtDlpFormatHelper.QualityMp3, null);
        Check(mp3Opts.IsExtractAudioMp3, "MP3 extract audio flag");
        Check(mp3Opts.IsAudioOnly, "MP3 is audio only");
        Check(mp3Opts.TargetExtension == ".mp3", "MP3 target extension");
        Check(mp3Opts.RequiresFfmpeg, "MP3 requires FFmpeg");
        Check(mp3Opts.FormatString == "bestaudio/best", "MP3 format selector");

        var m4aOpts = YtDlpFormatHelper.GetFormatOptions(YtDlpFormatHelper.QualityM4a, null);
        Check(!m4aOpts.IsExtractAudioMp3, "M4A does not extract with -x");
        Check(m4aOpts.IsAudioOnly, "M4A is audio only");
        Check(m4aOpts.TargetExtension == ".m4a", "M4A target extension");
        Check(!m4aOpts.RequiresFfmpeg, "M4A direct stream does not require FFmpeg");
        Check(m4aOpts.FormatString == "bestaudio[ext=m4a]/bestaudio/best", "M4A format selector");

        var f1080 = YtDlpFormatHelper.GetFormatOptions(YtDlpFormatHelper.Quality1080, null);
        Check(!f1080.IsAudioOnly, "1080 is video");
        Check(f1080.TargetExtension == ".mp4", "1080 extension .mp4");
        Check(f1080.RequiresFfmpeg, "1080 separate streams require FFmpeg");
        Check(f1080.FormatString.Contains("bestvideo[height<=1080]") && f1080.FormatString.Contains("/best"), "1080 fallback chain");

        var f720 = YtDlpFormatHelper.GetFormatOptions(YtDlpFormatHelper.Quality720, null);
        Check(f720.TargetExtension == ".mp4", "720 extension .mp4");
        Check(!f720.RequiresFfmpeg, "720 does not strictly require FFmpeg (fallback works)");
        Check(f720.FormatString.Contains("bestvideo[height<=720]") && f720.FormatString.Contains("/best"), "720 fallback chain");

        var f480 = YtDlpFormatHelper.GetFormatOptions(YtDlpFormatHelper.Quality480, null);
        Check(f480.FormatString.Contains("bestvideo[height<=480]") && f480.FormatString.Contains("/best"), "480 fallback chain");

        var fBest = YtDlpFormatHelper.GetFormatOptions(YtDlpFormatHelper.QualityBest, null);
        Check(fBest.RequiresFfmpeg, "Best UHD/1080+ requires FFmpeg");
        Check(fBest.FormatString.Contains("bestvideo[ext=mp4]+bestaudio[ext=m4a]"), "Best format chain");

        // 4. Argument List Building
        var mp3Args = YtDlpFormatHelper.BuildArguments(mp3Opts, "https://youtube.com/watch?v=abc#mp3", "out-part-0", @"C:\tools\ffmpeg\bin\ffmpeg.exe");
        Check(mp3Args.Contains("-x"), "MP3 arguments contain -x");
        Check(mp3Args.Contains("--audio-format") && mp3Args[mp3Args.IndexOf("--audio-format") + 1] == "mp3", "MP3 format arg");
        Check(!mp3Args.Contains("--merge-output-format"), "MP3 arguments do not include --merge-output-format");
        Check(mp3Args.Contains("--ffmpeg-location") && mp3Args[mp3Args.IndexOf("--ffmpeg-location") + 1] == @"C:\tools\ffmpeg\bin", "FFmpeg location arg");
        Check(mp3Args.Contains("https://youtube.com/watch?v=abc"), "URL has hash fragment stripped");

        var m4aArgs = YtDlpFormatHelper.BuildArguments(m4aOpts, "https://youtube.com/watch?v=abc", "out-part-0", null);
        Check(!m4aArgs.Contains("-x"), "M4A arguments do not contain -x");
        Check(!m4aArgs.Contains("--merge-output-format"), "M4A arguments do not include --merge-output-format");
        Check(m4aArgs.Contains("-f") && m4aArgs[m4aArgs.IndexOf("-f") + 1] == "bestaudio[ext=m4a]/bestaudio/best", "M4A format arg");

        var v1080Args = YtDlpFormatHelper.BuildArguments(f1080, "https://youtube.com/watch?v=abc", "out-part-0", null);
        Check(!v1080Args.Contains("-x"), "Video arguments do not contain -x");
        Check(v1080Args.Contains("--merge-output-format") && v1080Args[v1080Args.IndexOf("--merge-output-format") + 1] == "mp4", "Video merges to mp4");

        // 5. YouTube URL detection
        Check(DownloadManager.IsYoutubeUrl("https://www.youtube.com/watch?v=dQw4w9WgXcQ"), "youtube.com detection");
        Check(DownloadManager.IsYoutubeUrl("https://youtu.be/dQw4w9WgXcQ"), "youtu.be detection");
        Check(DownloadManager.IsYoutubeUrl("https://m.youtube.com/watch?v=dQw4w9WgXcQ"), "m.youtube.com detection");
        Check(!DownloadManager.IsYoutubeUrl("https://example.com/video.mp4"), "Non-YouTube URL detection");
        Check(!DownloadManager.IsYoutubeUrl(null), "Null URL detection");

        // 6. MP3 extension & template safety regressions
        Check(YtDlpFormatHelper.NormalizeQuality(null, "https://www.youtube.com/watch?v=abc123#quality=mp3") == YtDlpFormatHelper.QualityMp3, "URL fragment #quality=mp3");
        var ytTemplateArgs = YtDlpFormatHelper.BuildArguments(mp3Opts, "https://www.youtube.com/watch?v=abc123#quality=mp3", @"C:\staging\yt_0.%(ext)s", @"C:\ffmpeg\bin\ffmpeg.exe");
        Check(ytTemplateArgs.Contains(@"C:\staging\yt_0.%(ext)s"), "MP3 uses clean %(ext)s template without .part suffix collision");
        Check(ytTemplateArgs.Contains("https://www.youtube.com/watch?v=abc123"), "MP3 template strips #quality=mp3 fragment before passing to yt-dlp");
        _ = DownloadManager.FindFfmpeg();
        _ = DownloadManager.FindYtDlp();
    }
}
