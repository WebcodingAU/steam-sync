using AdVoid.Twitch;
using Xunit;

namespace AdVoid.Tests;

// Playlists shaped like Twitch's (2026-11), with made-up URLs.
public class TwitchTests
{
    private const string Master = """
        #EXTM3U
        #EXT-X-TWITCH-INFO:NODE="video-edge",SERVING-ID="x"
        #EXT-X-MEDIA:TYPE=VIDEO,GROUP-ID="chunked",NAME="1080p60 (source)",AUTOSELECT=YES,DEFAULT=YES
        #EXT-X-STREAM-INF:BANDWIDTH=8000000,RESOLUTION=1920x1080,CODECS="avc1.64002A,mp4a.40.2",VIDEO="chunked",FRAME-RATE=60.000
        https://a.playlist.ttvnw.net/v1/playlist/source.m3u8
        #EXT-X-MEDIA:TYPE=VIDEO,GROUP-ID="720p60",NAME="720p60",AUTOSELECT=YES,DEFAULT=YES
        #EXT-X-STREAM-INF:BANDWIDTH=3400000,RESOLUTION=1280x720,CODECS="avc1.4D401F,mp4a.40.2",VIDEO="720p60",FRAME-RATE=60.000
        https://a.playlist.ttvnw.net/v1/playlist/720p60.m3u8
        #EXT-X-MEDIA:TYPE=VIDEO,GROUP-ID="480p30",NAME="480p",AUTOSELECT=YES,DEFAULT=YES
        #EXT-X-STREAM-INF:BANDWIDTH=1400000,RESOLUTION=852x480,CODECS="avc1.4D401F,mp4a.40.2",VIDEO="480p30",FRAME-RATE=30.000
        https://a.playlist.ttvnw.net/v1/playlist/480p30.m3u8
        #EXT-X-MEDIA:TYPE=VIDEO,GROUP-ID="audio_only",NAME="audio_only",AUTOSELECT=NO,DEFAULT=NO
        #EXT-X-STREAM-INF:BANDWIDTH=160000,CODECS="mp4a.40.2",VIDEO="audio_only"
        https://a.playlist.ttvnw.net/v1/playlist/audio.m3u8
        """;

    private const string Live = """
        #EXTM3U
        #EXT-X-VERSION:3
        #EXT-X-TARGETDURATION:6
        #EXT-X-MEDIA-SEQUENCE:20815
        #EXT-X-DATERANGE:ID="source-1",CLASS="twitch-stream-source",START-DATE="2026-11-21T12:58:04.908Z",END-ON-NEXT=YES,X-TV-TWITCH-STREAM-SOURCE="live"
        #EXT-X-PROGRAM-DATE-TIME:2026-11-21T12:58:04.908Z
        #EXTINF:1.986,live
        https://x.hls.ttvnw.net/v1/segment/live1
        #EXT-X-PROGRAM-DATE-TIME:2026-11-21T12:58:06.894Z
        #EXTINF:1.985,live
        https://x.hls.ttvnw.net/v1/segment/live2
        """;

    // A mid-roll: two ad segments, then the stream again.
    private const string MidRoll = """
        #EXTM3U
        #EXT-X-VERSION:6
        #EXT-X-TARGETDURATION:5
        #EXT-X-MEDIA-SEQUENCE:100
        #EXT-X-DATERANGE:ID="stitched-ad-1",CLASS="twitch-stitched-ad",START-DATE="2026-11-21T12:58:33.984Z",DURATION=4.0
        #EXT-X-DATERANGE:ID="quartile-1-0",CLASS="twitch-ad-quartile",START-DATE="2026-11-21T12:58:33.984Z",DURATION=2.000
        #EXT-X-DISCONTINUITY
        #EXT-X-MAP:URI="https://x.hls.ttvnw.net/v1/segment/adinit"
        #EXT-X-PROGRAM-DATE-TIME:2026-11-21T12:58:33.984Z
        #EXTINF:2.000,Amazon|2474283100495.0
        https://x.hls.ttvnw.net/v1/segment/ad1
        #EXT-X-PROGRAM-DATE-TIME:2026-11-21T12:58:35.984Z
        #EXTINF:2.000,Amazon|2474283100495.0
        https://x.hls.ttvnw.net/v1/segment/ad2
        #EXT-X-DISCONTINUITY
        #EXT-X-MAP:URI="https://x.hls.ttvnw.net/v1/segment/liveinit"
        #EXT-X-PROGRAM-DATE-TIME:2026-11-21T12:58:37.984Z
        #EXTINF:2.000,live
        https://x.hls.ttvnw.net/v1/segment/live3
        #EXT-X-TWITCH-PREFETCH:https://x.hls.ttvnw.net/v1/segment/next
        """;

    [Fact]
    public void ReadsTheQualities()
    {
        var variants = Hls.ParseMaster(Master);
        Assert.Equal(4, variants.Count);
        Assert.Equal(new Variant("https://a.playlist.ttvnw.net/v1/playlist/source.m3u8", "1080p60 (source)", "chunked", 1080, 60, 8000000, "avc1.64002A"), variants[0]);
        Assert.Equal("", variants[3].Codec); // audio only
        Assert.Equal("480p", variants[2].Name);
        Assert.Equal(0, variants[3].Height);
    }

    // The 2026 format: no #EXT-X-MEDIA, names in IVS-NAME, ids in STABLE-VARIANT-ID.
    private const string MasterIvs = """
        #EXTM3U
        #EXT-X-SESSION-DATA:DATA-ID="SUPPRESS",VALUE="false"
        #EXT-X-STREAM-INF:BANDWIDTH=6348158,CODECS="avc1.64002A,mp4a.40.2",RESOLUTION=1920x1080,FRAME-RATE=59.940,STABLE-VARIANT-ID="1080p60",IVS-NAME="1080p60",IVS-VARIANT-SOURCE="source"
        https://d1.cloudfront.net/x/1080p60/index-dvr.m3u8
        #EXT-X-STREAM-INF:BANDWIDTH=1459403,CODECS="avc1.4D401F,mp4a.40.2",RESOLUTION=852x480,FRAME-RATE=30.221,STABLE-VARIANT-ID="480p30",IVS-NAME="480p",IVS-VARIANT-SOURCE="transcode"
        https://d1.cloudfront.net/x/480p30/index-dvr.m3u8
        """;

    [Fact]
    public void ReadsTheNewerQualities()
    {
        var variants = Hls.ParseMaster(MasterIvs);
        Assert.Equal(2, variants.Count);
        Assert.Equal(new Variant("https://d1.cloudfront.net/x/480p30/index-dvr.m3u8", "480p", "480p30", 480, 30.221, 1459403, "avc1.4D401F"), variants[1]);
        Assert.Equal("1080p60", variants[0].Name);
    }

    [Fact]
    public async Task KnowsMediaPlaylistsFromTheirMaster()
    {
        var ads = new TwitchAds(new HttpClient(new Canned(MasterIvs)));
        var media = "https://d1.cloudfront.net/x/480p30/index-dvr.m3u8";
        Assert.Equal(PlaylistKind.None, ads.Kind(media));
        await ads.FetchAsync("https://usher.ttvnw.net/api/v2/channel/hls/someone.m3u8?sig=x", []);
        Assert.Equal(PlaylistKind.Media, ads.Kind(media));
    }

    private sealed class Canned(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    [Fact]
    public void PicksTheClosestQuality()
    {
        var variants = Hls.ParseMaster(Master);
        var autoplay = variants.Where(v => v.Group == "480p30").ToList();
        Assert.Equal("720p60", Hls.Closest(variants, variants[1])!.Group);                    // same quality
        Assert.Equal("480p30", Hls.Closest(autoplay, variants[0])!.Group);                    // the best one there is
        Assert.Equal("chunked", Hls.Closest(variants, null)!.Group);                          // unknown: the best
        Assert.Equal("480p30", Hls.Closest(variants, variants[1] with { Group = "x", Height = 600 })!.Group); // tallest not taller
        Assert.Null(Hls.Closest(variants.Where(v => v.Height == 0).ToList(), variants[0]));   // audio only
    }

    [Fact]
    public void NeverSwitchesCodec()
    {
        var hevc1440 = new Variant("u", "1440p60", "1440p60", 1440, 60, 9000000, "hev1.1.6.L150.90");
        var av1440 = hevc1440 with { Codec = "av01.0.12M.08" };
        var avc = Hls.ParseMaster(Master);                                           // 1080p/720p/480p, all H.264
        Assert.Null(Hls.Closest(avc, hevc1440));                                      // no HEVC copy: nothing to swap to
        var mixed = avc.Append(hevc1440 with { Url = "h" }).Append(av1440 with { Url = "a", Group = "1440p60-av1" }).ToList();
        Assert.Equal("h", Hls.Closest(mixed, hevc1440)!.Url);                         // the HEVC one, even with others the same height
        Assert.Equal("a", Hls.Closest(mixed, av1440 with { Group = "x" })!.Url);
        Assert.Equal("chunked", Hls.Closest(mixed, avc[0])!.Group);                   // H.264 stays H.264
        Assert.Equal("chunked", Hls.Closest(avc, hevc1440 with { Codec = "avc1.640033" })!.Group); // H.264 1440p: 1080p is fine
        Assert.Equal("hevc", Hls.CodecFamily("hvc1.2.4.L153"));
        Assert.Equal("avc", Hls.CodecFamily("avc1.4D401F"));
    }

    [Fact]
    public void SpotsAds()
    {
        Assert.False(Hls.HasAds(Live));
        Assert.True(Hls.HasAds(MidRoll));
        Assert.True(Hls.HasAds(Live.Replace(",live\nhttps://x.hls.ttvnw.net/v1/segment/live2", ",Amazon|1\nhttps://x.hls.ttvnw.net/v1/segment/live2")));
        Assert.True(Hls.HasLive(MidRoll));
        Assert.False(Hls.HasLive(MidRoll.Replace("2.000,live", "2.000,Amazon|1")));
    }

    [Fact]
    public void CutsTheAdOut()
    {
        var cut = Hls.StripAds(MidRoll);
        Assert.False(Hls.HasAds(cut));
        Assert.DoesNotContain("segment/ad", cut);
        Assert.DoesNotContain("PREFETCH", cut);
        Assert.Contains("https://x.hls.ttvnw.net/v1/segment/live3", cut);
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:102\n", cut);           // two segments removed ahead of the first kept
        Assert.Contains("12:58:37.984Z\n#EXTINF:2.000,live", cut);       // the kept segment keeps its own tags
        Assert.Equal(1, cut.Split('\n').Count(l => l.StartsWith("#EXT-X-DISCONTINUITY")));
    }

    [Fact]
    public void AnAllAdPlaylistBecomesEmpty()
    {
        var cut = Hls.StripAds(MidRoll.Replace("2.000,live", "2.000,Amazon|1"));
        Assert.DoesNotContain("#EXTINF", cut);
        Assert.StartsWith("#EXTM3U\n", cut);
    }

    // A pre-roll as Twitch serves it since December 2026 (MPEG-TS, numbered from 0, ad titles FT|, Amazon|, DCM|), just
    // as the stream comes in after it.
    private const string PreRoll = """
        #EXTM3U
        #EXT-X-VERSION:3
        #EXT-X-TARGETDURATION:6
        #EXT-X-MEDIA-SEQUENCE:0
        #EXT-X-DATERANGE:ID="stitched-ad-1",CLASS="twitch-stitched-ad",START-DATE="2026-12-09T03:55:00.000Z",DURATION=6.0
        #EXT-X-DISCONTINUITY
        #EXT-X-PROGRAM-DATE-TIME:2026-12-09T03:55:00.000Z
        #EXTINF:2.000,FT|11441043-66
        https://x.j.cloudfront.hls.ttvnw.net/v1/segment/ft1.ts
        #EXTINF:2.000,FT|11441043-66
        https://x.j.cloudfront.hls.ttvnw.net/v1/segment/ft2.ts?x=1
        #EXT-X-DISCONTINUITY
        #EXTINF:2.000,DCM|262367740
        https://x.j.cloudfront.hls.ttvnw.net/v1/segment/dcm1.ts
        #EXT-X-DISCONTINUITY
        #EXT-X-PROGRAM-DATE-TIME:2026-12-09T03:55:06.000Z
        #EXTINF:2.000,live
        https://x.j.cloudfront.hls.ttvnw.net/v1/segment/live1.ts
        #EXTINF:2.000,live
        https://x.j.cloudfront.hls.ttvnw.net/v1/segment/live2.ts
        #EXT-X-TWITCH-PREFETCH:https://x.j.cloudfront.hls.ttvnw.net/v1/segment/next.ts
        """;

    [Fact]
    public void BlanksTheAdOutInsteadOfEmptyingThePlaylist()
    {
        // Twitch's player takes a playlist with no segments for the channel going offline, so the ad segments stay,
        // pointed at the blank on their own host (the player drops a segment address's query string).
        var blanked = Hls.BlankAds(PreRoll).Split('\n').ToList();
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:0", blanked);                // nothing removed: same numbering
        Assert.Equal(5, blanked.Count(l => l.StartsWith("#EXTINF:")));
        Assert.Contains("https://x.j.cloudfront.hls.ttvnw.net/advoid-blank/v1/segment/ft1.ts", blanked);
        Assert.Contains("https://x.j.cloudfront.hls.ttvnw.net/advoid-blank/v1/segment/ft2.ts?x=1", blanked);
        Assert.Contains("https://x.j.cloudfront.hls.ttvnw.net/advoid-blank/v1/segment/dcm1.ts", blanked);
        Assert.Contains("https://x.j.cloudfront.hls.ttvnw.net/v1/segment/live1.ts", blanked);
        Assert.DoesNotContain(blanked, l => l.EndsWith("/v1/segment/ft1.ts") && !l.Contains("advoid-blank"));
        Assert.DoesNotContain(blanked, l => l.Contains("twitch-stitched-ad") || l.Contains("PREFETCH"));
        Assert.False(Hls.HasAds(string.Join('\n', blanked)));

        // Every blank has the same timestamps, so each one starts afresh (and the stream after them too): one
        // discontinuity before each of the three blanks, one before the stream, none added inside the stream.
        Assert.Equal(4, blanked.Count(l => l == "#EXT-X-DISCONTINUITY"));
        for (var i = 0; i < blanked.Count; i++)
            if (blanked[i].Contains("advoid-blank"))
                Assert.Contains("#EXT-X-DISCONTINUITY", blanked[(i - 3)..i]);
        var live2 = blanked.IndexOf("https://x.j.cloudfront.hls.ttvnw.net/v1/segment/live2.ts");
        Assert.NotEqual("#EXT-X-DISCONTINUITY", blanked[live2 - 2]);
    }

    [Fact]
    public void AnAllAdPreRollKeepsItsSegments()
    {
        var allAds = PreRoll[..PreRoll.IndexOf("#EXT-X-DISCONTINUITY\n#EXT-X-PROGRAM-DATE-TIME:2026-12-09T03:55:06", StringComparison.Ordinal)];
        var blanked = Hls.BlankAds(allAds);
        Assert.Equal(3, blanked.Split('\n').Count(l => l.Contains("/advoid-blank/")));
        Assert.False(Hls.HasAds(blanked));
        Assert.False(Hls.HasLive(Hls.StripAds(allAds)));                    // what an empty cut would have left
        Assert.DoesNotContain("#EXTINF", Hls.StripAds(allAds));
    }

    [Fact]
    public void FragmentedMp4AdsGetAnMp4Blank()
    {
        // An fMP4 stream's segments only play with the setup file their #EXT-X-MAP names: the ad's is blanked with
        // it, and the stream's own is back in force after the ad.
        const string host = "https://x.hls.ttvnw.net/";
        Assert.Equal($"""
            #EXTM3U
            #EXT-X-VERSION:6
            #EXT-X-TARGETDURATION:5
            #EXT-X-MEDIA-SEQUENCE:100
            #EXT-X-DISCONTINUITY
            #EXT-X-MAP:URI="{host}advoid-blank-init/v1/segment/adinit"
            #EXT-X-PROGRAM-DATE-TIME:2026-11-21T12:58:33.984Z
            #EXTINF:2.000,Amazon|2474283100495.0
            {host}advoid-blank-mp4/v1/segment/ad1
            #EXT-X-DISCONTINUITY
            #EXT-X-PROGRAM-DATE-TIME:2026-11-21T12:58:35.984Z
            #EXTINF:2.000,Amazon|2474283100495.0
            {host}advoid-blank-mp4/v1/segment/ad2
            #EXT-X-DISCONTINUITY
            #EXT-X-MAP:URI="{host}v1/segment/liveinit"
            #EXT-X-PROGRAM-DATE-TIME:2026-11-21T12:58:37.984Z
            #EXTINF:2.000,live
            {host}v1/segment/live3

            """.Replace("\r", ""), Hls.BlankAds(MidRoll, "avc1.4D401F"));
        Assert.False(Hls.HasAds(Hls.BlankAds(MidRoll)));
    }

    [Fact]
    public void AnAllAdMp4PreRollKeepsItsSegments()
    {
        // As kaicenat opened on 2026-12-11: nothing but ads, then the stream's map a poll before its first segment.
        var allAds = MidRoll[..MidRoll.IndexOf("#EXT-X-PROGRAM-DATE-TIME:2026-11-21T12:58:37.984Z", StringComparison.Ordinal)];
        var blanked = Hls.BlankAds(allAds);
        Assert.Equal(2, blanked.Split('\n').Count(l => l.StartsWith("#EXTINF:")));
        Assert.DoesNotContain("liveinit", blanked);
        Assert.DoesNotContain("#EXTINF", Hls.StripAds(allAds)); // what an empty cut would have left
    }

    [Fact]
    public void Mp4AdsInAnotherCodecAreStillCutOut() =>
        Assert.Equal(Hls.StripAds(MidRoll), Hls.BlankAds(MidRoll, "hev1.1.6.L150"));

    [Fact]
    public void AnswersEachBlankWithItsOwnFile()
    {
        static string Box(ReadOnlyMemory<byte> file) => System.Text.Encoding.ASCII.GetString(file.Span[4..8]);
        Assert.Equal("video/mp2t", Hls.BlankFor("https://x.ttvnw.net/advoid-blank/v1/a.ts")!.Value.ContentType);
        Assert.Equal(0x47, Hls.BlankFor("https://x.ttvnw.net/advoid-blank/v1/a.ts")!.Value.Body.Span[0]);
        Assert.Equal("ftyp", Box(Hls.BlankFor("https://x.ttvnw.net/advoid-blank-init/v1/a.mp4")!.Value.Body));
        Assert.Equal("moof", Box(Hls.BlankFor("https://x.ttvnw.net/advoid-blank-mp4/v1/a.mp4")!.Value.Body));
        Assert.Null(Hls.BlankFor("https://x.ttvnw.net/v1/a.mp4"));
        Assert.Null(Hls.BlankFor("https://x.ttvnw.net/v1/advoid-blank/a.mp4"));
    }

    [Theory]
    [InlineData("https://x.j.cloudfront.hls.ttvnw.net/v1/segment/a.ts", "https://x.j.cloudfront.hls.ttvnw.net/advoid-blank/v1/segment/a.ts")]
    [InlineData("https://a.b.hls.live-video.net/v1/segment/a.ts?t=1", "https://a.b.hls.live-video.net/advoid-blank/v1/segment/a.ts?t=1")]
    [InlineData("v1/segment/relative.ts", null)]
    [InlineData("http://x.hls.ttvnw.net/v1/segment/a.ts", null)]
    public void MarksBlankedSegments(string segment, string? blank)
    {
        Assert.Equal(blank, Hls.BlankUrl(segment));
        Assert.False(Hls.IsBlankUrl(segment));
        if (blank is not null) Assert.True(Hls.IsBlankUrl(blank));
    }

    [Fact]
    public void TheBlankIsMpegTs()
    {
        var blank = Hls.BlankSegment.Span;
        Assert.True(blank.Length >= 188 && blank.Length % 188 == 0);       // whole 188-byte transport packets
        for (var i = 0; i < blank.Length; i += 188) Assert.Equal(0x47, blank[i]); // each starting with the sync byte
    }

    [Fact]
    public void LiveIsUntouched()
    {
        var cut = Hls.StripAds(Live);
        Assert.Equal(Live.Replace("\r", "").TrimEnd() + "\n", cut);
        Assert.Equal(cut, Hls.BlankAds(Live));
    }

    [Theory]
    [InlineData("https://usher.ttvnw.net/api/v2/channel/hls/nix.m3u8?acmb=x&sig=y", PlaylistKind.Master)]
    [InlineData("https://usher.ttvnw.net/api/channel/hls/some_one.m3u8?token=x", PlaylistKind.Master)]
    [InlineData("https://aps21.playlist.ttvnw.net/v1/playlist/Cs0HBpPb1sRk.m3u8", PlaylistKind.Media)]
    [InlineData("https://aps21.playlist.ttvnw.net/v1/playlist/Cs0HBpPb1sRk", PlaylistKind.Media)]
    [InlineData("https://video-weaver.syd03.hls.ttvnw.net/v1/playlist/abc.m3u8", PlaylistKind.Media)]
    [InlineData("https://x.j.cloudfront.hls.ttvnw.net/v1/segment/abc", PlaylistKind.None)]
    [InlineData("https://aps23.playlist.ttvnw.net/trigger/abc", PlaylistKind.None)]
    [InlineData("https://usher.ttvnw.net/vod/123.m3u8", PlaylistKind.None)]
    [InlineData("https://evil.example/v1/playlist/x.m3u8", PlaylistKind.None)]
    [InlineData("http://aps21.playlist.ttvnw.net/v1/playlist/x.m3u8", PlaylistKind.None)]
    public void ClassifiesRequests(string url, PlaylistKind kind) => Assert.Equal(kind, TwitchAds.Classify(url));
}
