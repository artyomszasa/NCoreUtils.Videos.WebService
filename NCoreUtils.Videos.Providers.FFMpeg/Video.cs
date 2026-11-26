using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using NCoreUtils.FFMpeg;
using NCoreUtils.Videos.Internal;

namespace NCoreUtils.Videos.FFMpeg;

public sealed class Video(
    ILogger<Video> logger,
    AVFormatInputContext inCtx,
    int? videoStreamIndex,
    int? audioStreamIndex,
    bool singleThread) : IVideo
{
    internal readonly struct GraphConfiguration
    {
        public AVFilterGraph Graph { get; }

        public AVBufferSourceContext Src { get; }

        public AVBufferSinkContext Sink { get; }

        public GraphConfiguration(AVFilterGraph graph, AVBufferSourceContext src, AVBufferSinkContext sink)
        {
            Graph = graph;
            Src = src;
            Sink = sink;
        }
    }

    internal readonly struct TransformationInfo
    {
        public int InStreamIndex { get; }

        public AVCodecContext DecoderContext { get; }

        public GraphConfiguration? GraphConfiguration { get; }

        public AVCodecContext EncoderContext { get; }

        public int OutStreamIndex { get; }

        public AVRational PreOutTimeBase { get; }

        public TransformationInfo(
            int inStreamIndex,
            AVCodecContext decoderContext,
            GraphConfiguration? graphConfiguration,
            AVCodecContext encoderContext,
            int outStreamIndex,
            AVRational preOutTimeBase)
        {
            InStreamIndex = inStreamIndex;
            DecoderContext = decoderContext ?? throw new ArgumentNullException(nameof(decoderContext));
            GraphConfiguration = graphConfiguration;
            EncoderContext = encoderContext ?? throw new ArgumentNullException(nameof(encoderContext));
            OutStreamIndex = outStreamIndex;
            PreOutTimeBase = preOutTimeBase;
        }
    }

    private const int MaxPendingPackets = 32;

    private static AVPixelFormat ParseVideoPixelFormatSetting(string? name)
        => AVPixelFormatDescriptor.TryParsePixelFormat(name, out var pixelFormat)
            ? pixelFormat
            : AVPixelFormat.AV_PIX_FMT_YUV420P;

    public ILogger<Video> Logger { get; } = logger;

    public AVFormatInputContext InCtx { get; } = inCtx;

    public int? VideoStreamIndex { get; } = videoStreamIndex;

    public int? AudioStreamIndex { get; } = audioStreamIndex;

    public bool SingleThread { get; } = singleThread;

    public Size Size
    {
        get
        {
            if (VideoStreamIndex is int index)
            {
                var stream = InCtx.Streams[index];
                return GetDisplaySize(stream.CodecParameters.Width, stream.CodecParameters.Height, GetRotation(stream));
            }
            return default;
        }
    }

    /// <summary>
    /// Clockwise rotation (0, 90, 180 or 270) applied to the decoded frames, see <see cref="GetRotation" />.
    /// </summary>
    public int Rotation => VideoStreamIndex is int index ? GetRotation(InCtx.Streams[index]) : 0;

    /// <summary>
    /// Clockwise rotation (0, 90, 180 or 270) the frames of the stream must be displayed with according to its display
    /// matrix (e.g. videos recorded in portrait mode by phones), same as the autorotation of the ffmpeg CLI. Mirroring
    /// and arbitrary angles are not supported (0 is returned).
    /// </summary>
    private static int GetRotation(AVStreamView stream)
    {
        if (!stream.CodecParameters.TryGetCodedSideData(AVPacketSideDataType.AV_PKT_DATA_DISPLAYMATRIX, out var data)
            || data.Length != 9 * sizeof(int))
        {
            return 0;
        }
        // see av_display_rotation_get (16.16 fixed point values, the scale cancels out)
        var m = MemoryMarshal.Cast<byte, int>(data);
        var scale0 = Math.Sqrt((double)m[0] * m[0] + (double)m[3] * m[3]);
        var scale1 = Math.Sqrt((double)m[1] * m[1] + (double)m[4] * m[4]);
        if (scale0 == 0.0 || scale1 == 0.0)
        {
            return 0;
        }
        var degrees = (int)Math.Round(Math.Atan2(m[1] / scale1, m[0] / scale0) * 180.0 / Math.PI);
        var normalized = ((degrees % 360) + 360) % 360;
        return normalized switch
        {
            90 => 90,
            180 => 180,
            270 => 270,
            _ => 0
        };
    }

    private static Size GetDisplaySize(int width, int height, int rotation)
        => rotation is 90 or 270 ? new(height, width) : new(width, height);

    /// <summary>
    /// Adds the filters rotating the decoded frames (<c>transpose</c>, or <c>hflip</c> + <c>vflip</c> for 180°).
    /// </summary>
    private static void AddRotationFilters(AVFilterGraph graph, int rotation, List<AVFilterContext> filters)
    {
        switch (rotation)
        {
            case 90:
                filters.Add(AVFilterContext.Create(filterName: "transpose", name: "rotate", graph: graph, "dir=clock"));
                break;
            case 180:
                filters.Add(AVFilterContext.Create(filterName: "hflip", name: "rotate-hflip", graph: graph));
                filters.Add(AVFilterContext.Create(filterName: "vflip", name: "rotate-vflip", graph: graph));
                break;
            case 270:
                filters.Add(AVFilterContext.Create(filterName: "transpose", name: "rotate", graph: graph, "dir=cclock"));
                break;
        }
    }

    public string? VideoCodec
        => VideoStreamIndex is int index
            ? AVCodec.FindDecoder(InCtx.Streams[index].CodecId).Name ?? string.Empty
            : default;

    public string? AudioCodec => AudioStreamIndex is int index
        ? AVCodec.FindDecoder(InCtx.Streams[index].CodecId).Name ?? string.Empty
        : default;

    public ValueTask DisposeAsync()
        => InCtx.DisposeAsync();

    public ValueTask<VideoInfo> GetVideoInfoAsync(CancellationToken cancellationToken = default)
    {
        var duration = TimeSpan.Zero;
        var streamInfos = new List<MediaStreamInfo>(InCtx.StreamCount);
        int? videoStreamIndex = default;
        int? audioStreamIndex = default;
        foreach (var stream in InCtx.Streams)
        {
            var streamDuration = stream.GetDuration();
            var codecType = stream.CodecParameters.CodecType;
            var displaySize = GetDisplaySize(
                stream.CodecParameters.Width,
                stream.CodecParameters.Height,
                codecType == AVMediaType.AVMEDIA_TYPE_VIDEO ? GetRotation(stream) : 0
            );
            duration = Max(streamDuration, duration);
            streamInfos.Add(new MediaStreamInfo(
                stream.Index,
                codecType switch
                {
                    AVMediaType.AVMEDIA_TYPE_VIDEO => MediaStreamTypes.Video,
                    AVMediaType.AVMEDIA_TYPE_AUDIO => MediaStreamTypes.Audio,
                    AVMediaType.AVMEDIA_TYPE_UNKNOWN => MediaStreamTypes.Unknown,
                    _ => MediaStreamTypes.Other
                },
                AVCodec.TryFindDecoder(stream.CodecId, out var codec) ? codec.Name : "unknown",
                duration: streamDuration,
                width: displaySize.Width,
                height: displaySize.Height
            ));
            if (codecType == AVMediaType.AVMEDIA_TYPE_VIDEO)
            {
                videoStreamIndex ??= stream.Index;
            }
            if (codecType == AVMediaType.AVMEDIA_TYPE_AUDIO)
            {
                audioStreamIndex ??= stream.Index;
            }
        }
        var info = new VideoInfo(
            duration,
            streams: streamInfos,
            videoStreamIndex: videoStreamIndex,
            audioStreamIndex: audioStreamIndex
        );
        return new(info);

        static TimeSpan Max(TimeSpan a, TimeSpan b)
            => a > b ? a : b;
    }

    private Size GetFinalSize(IReadOnlyList<VideoTransformation> transformations)
    {
        var size = Size;
        foreach (var transformation in transformations)
        {
            size = transformation.GetTargetSize() ?? size;
        }
        return size;
    }

    private AVCodecContext InitializeVideoEncoderContext(
        AVStreamView inStream,
        AVCodecContext decoderContext,
        VideoSettings? videoSettings,
        int quality,
        IReadOnlyList<VideoTransformation> transformations)
    {
        var size = GetFinalSize(transformations);
        var encoderContext = AVCodecContext.CreateEncoderContext("libx264");
        encoderContext.PixelFormat = ParseVideoPixelFormatSetting(videoSettings?.PixelFormat);
        encoderContext.Width = size.Width;
        encoderContext.Height = size.Height;
        encoderContext.CodedWidth = size.Width;
        encoderContext.CodedHeight = size.Height;
        encoderContext.TimeBase = decoderContext.FrameRate switch
        {
            { Numerator: 0 } => encoderContext.Codec.SupportedFramerates switch
            {
                [ var f, .. ] => f,
                _ => inStream.TimeBase
            },
            _ => decoderContext.FrameRate.Reciprocal()
        };
        var isar = inStream.SampleAspectRatio;
        var iratio = new AVRational(inStream.CodecParameters.Width, inStream.CodecParameters.Height).Reduce();
        var oratio = new AVRational(size.Width, size.Height).Reduce();
        var osar = isar * oratio / iratio;
        encoderContext.SampleAspectRatio = osar;
        encoderContext.FieldOrder = AVFieldOrder.AV_FIELD_PROGRESSIVE;
        if (videoSettings is X264Settings settings)
        {
            if (settings.BitRate is long bitRate)
            {
                encoderContext.BitRate = bitRate;
                encoderContext.RcMaxRate = bitRate;
                encoderContext.RcBufferSize = 8 * 1024 * 1024;
            }
            else
            {
                // CRF --> 0 (best) - 51 (worst)
                var crf = (int)Math.Round((100.0 - (double)Math.Min(100, Math.Max(0, quality))) / 100.0 * 51.0);
                encoderContext.SetOption("crf", crf);
            }
            if (!string.IsNullOrEmpty(settings.Preset))
            {
                encoderContext.SetOption("preset", settings.Preset);
            }
        }
        return encoderContext;
    }

    private GraphConfiguration InitializeVideoGraph(
        AVCodecContext decoderContext,
        AVStreamView istream,
        IReadOnlyList<VideoTransformation> transformations)
    {
        var graph = AVFilterGraph.Alloc();
        // NOTE: disposed by AVFilterGraph
        var buffersrc = graph.CreateBuffer("in", decoderContext, istream);
        // NOTE: disposed by AVFilterGraph
        var buffersink = graph.CreateBufferSink("out");
        // NOTE: disposed by AVFilterGraph
        var txs = new List<AVFilterContext>();
        // the transformations are computed for the displayed (rotated) size, the frames are rotated first
        AddRotationFilters(graph, Rotation, txs);
        foreach (var transformation in transformations)
        {
            var tx = transformation.CreateAVFilterContext(graph);
            if (tx is not null)
            {
                txs.Add(tx);
            }
        }
        // LINK ********************************************************************************************************
        for (var i = 0; i < txs.Count; ++i)
        {
            AVFilterContext.Link(
                source: 0 == i ? buffersrc : txs[i - 1],
                sourcePad: 0,
                destination: txs[i],
                destinationPad: 0
            );
        }
        AVFilterContext.Link(
            source: txs[^1],
            sourcePad: 0,
            destination: buffersink,
            destinationPad: 0
        );
        // VALIDATE ****************************************************************************************************
        graph.Configure();
        return new(graph, buffersrc, buffersink);
    }

    private TransformationInfo InitializeVideoTransformation(
        int inStreamIndex,
        VideoSettings? videoSettings,
        int quality,
        IReadOnlyList<VideoTransformation> transformations)
    {
        var inStream = InCtx.Streams[inStreamIndex];
        var timeBase = inStream.TimeBase;
        // VIDEO DECODER CONTEXT ***************************************************************************************
        // NOTE: disposed by Decoder
        var decoderContext = AVCodecContext.CreateDecoderContext(inStream);
        // FILTER GRAPH CONTEXT ****************************************************************************************
        var txs = transformations.WhereRealTransformation().ToList();
        // NOTE: disposed by GraphTransformation
        GraphConfiguration? graphConfiguration;
        if (txs.Count == 0 && Rotation == 0)
        {
            graphConfiguration = default;
        }
        else
        {
            var config = InitializeVideoGraph(decoderContext, inStream, txs);
            timeBase = config.Sink.Inputs[0].TimeBase;
            graphConfiguration = config;
        }
        // VIDEO ENCODER CONTEXT ***************************************************************************************
        // NOTE: disposed by the Encoder
        var encoderContext = InitializeVideoEncoderContext(inStream, decoderContext, videoSettings, quality, txs);
        // CREATE TRANSFORMATION ***************************************************************************************
        return new TransformationInfo(
            inStreamIndex: inStreamIndex,
            decoderContext: decoderContext,
            graphConfiguration: graphConfiguration,
            encoderContext: encoderContext,
            outStreamIndex: 0,
            preOutTimeBase: timeBase
        );
    }

    private static AVCodecContext InitializeAudioEncoderContext(AVStreamView inStream)
    {
        var encoderContext = AVCodecContext.CreateEncoderContext("aac");
        encoderContext.TimeBase = inStream.TimeBase;
        encoderContext.OverwriteChannelLayout(inStream.CodecParameters.ChannelLayout);
        encoderContext.SampleFormat = encoderContext.Codec.SampleFormats[0];
        encoderContext.SampleRate = inStream.CodecParameters.SampleRate;
        encoderContext.FieldOrder = AVFieldOrder.AV_FIELD_PROGRESSIVE;
        return encoderContext;
    }

    private TransformationInfo InitializeAudioTransformation(
        int inStreamIndex,
        bool hasVideo)
    {
        var inStream = InCtx.Streams[inStreamIndex];
        var timeBase = inStream.TimeBase;
        // AUDIO DECODER CONTEXT ***************************************************************************************
        // NOTE: disposed by Decoder
        var decoderContext = AVCodecContext.CreateDecoderContext(inStream);
        Logger.LogAudioCodecContextInitialized("decode", decoderContext);
        // AUDIO ENCODER CONTEXT ***************************************************************************************
        // NOTE: disposed by the Encoder
        var encoderContext = InitializeAudioEncoderContext(inStream);
        Logger.LogAudioCodecContextInitialized("encode", encoderContext);
        // CREATE TRANSFORMATION ***************************************************************************************
        return new TransformationInfo(
            inStreamIndex: inStreamIndex,
            decoderContext: decoderContext,
            graphConfiguration: default,
            encoderContext: encoderContext,
            outStreamIndex: hasVideo ? 1 : 0,
            preOutTimeBase: timeBase
        );
    }

    private Decoder CreateTransformation(TransformationInfo transformation, IConsumer<AVPacket> consumer)
    {
        // NOTE: disposed either by the Decoder or by the Graph
        var encoder = new Encoder(transformation.EncoderContext, transformation.OutStreamIndex, consumer);
        // NOTE: disposed by the Demuxer
        return new Decoder(
            decoderCtx: transformation.DecoderContext,
            // NOTE: disposed by Decoder
            consumer: transformation.GraphConfiguration is GraphConfiguration videoConf
                ? new GraphTransformation(
                    graph: videoConf.Graph,
                    inBuffer: videoConf.Src,
                    outBuffer: videoConf.Sink,
                    consumer: encoder
                )
                : encoder
        );
    }

    class CopySink(OutputWriter writer, int mappedStreamIndex) : IConsumer<AVPacket>
    {
        public void Consume(AVPacket item)
        {
            item.StreamIndex = mappedStreamIndex;
            writer.Consume(item);
        }

        public void Dispose() { /* noop */  }

        public void Flush() { /* noop */ }
    }

    public async ValueTask WriteToAsync(
        Stream stream,
        IReadOnlyList<VideoTransformation> transformations,
        VideoSettings? videoSettings,
        string? audioType,
        int quality = 85,
        bool optimize = true,
        CancellationToken cancellationToken = default)
    {
        var v = VideoStreamIndex is int videoStreamIndex
            ? InitializeVideoTransformation(videoStreamIndex, videoSettings, quality, transformations)
            : default(TransformationInfo?);
        var a = AudioStreamIndex is int audioStreamIndex && audioType != "none"
            ? InitializeAudioTransformation(audioStreamIndex, v.HasValue)
            : default(TransformationInfo?);

        // FORMAT OUTPUT CONTEXT ***************************************************************************************
        // NOTE: disposed by OutputWriter
        var outCtx = AVFormatOutputContext.CreateOutputContext(
            format: AVOutputFormat.Guess(filename: "out.mp4"),
            outputStream: stream
        );
        var streamIndexMapping = new Dictionary<int, int>();
        if (v is TransformationInfo vt0)
        {
            ApplyVideoTransformation(InCtx, outCtx, vt0);
        }
        if (a is TransformationInfo at0)
        {
            ApplyAudioTransformation(InCtx, outCtx, at0);
        }
        // BUILD PIPELINE **********************************************************************************************
        // INPUT -> DEMUXER -> (DECODER -> GRAPH? -> ENCODER)+ -> MUXER -> OUTPUT
        // OUTPUT WRITER **********************************************************************************************
        // NOTE: disposed by the Muxer
        var outputWriter = new OutputWriter(
            outCtx: outCtx,
            sourceTimeBases: new Dictionary<int, AVRational> { v, a }
        );
        // MUXER *******************************************************************************************************
        // NOTE: disposed by the Encoder
        var muxer = new Muxer(outputWriter);
        // VIDEO *******************************************************************************************************
        // NOTE: disposed by Demuxer
        var videoPipeline = v is TransformationInfo vt
            ? CreateTransformation(vt, muxer)
            : default;
        // AUDIO *******************************************************************************************************
        // NOTE: disposed by Demuxer
        IConsumer<AVPacket>? audioPipeline = a is TransformationInfo at
            ? audioType == "copy"
                ? new CopySink(outputWriter, at.OutStreamIndex)
                : CreateTransformation(at, muxer)
            : default;
        // DEMUXER *****************************************************************************************************
        using var demuxer = new Demuxer(new Dictionary<int, IConsumer<AVPacket>>
        {
            { v?.InStreamIndex, videoPipeline },
            { a?.InStreamIndex, audioPipeline },
        });
        // EXECUTE PIPELINE ********************************************************************************************
        cancellationToken.ThrowIfCancellationRequested();
        if (SingleThread)
        {
            using var packet = AVPacket.CreatePacket();
            while (InCtx.ReadFrame(packet))
            {
                cancellationToken.ThrowIfCancellationRequested();
                demuxer.Consume(packet);
                packet.Unref();
            }
        }
        else
        {
            var queue = Channel.CreateBounded<AVPacket>(new BoundedChannelOptions(MaxPendingPackets)
            {
                AllowSynchronousContinuations = false,
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true
            });

            ExceptionDispatchInfo? error = default;
            using var onErrorCancellation = new CancellationTokenSource();
            using var compositeCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                onErrorCancellation.Token
            );
            var producer = ProduceAsync(Logger, InCtx, queue.Writer, compositeCancellation.Token);
            await ConsumeAsync(
                logger: Logger,
                consumer: demuxer,
                reader: queue.Reader,
                notifyFailure: err =>
                {
                    error = err;
                    onErrorCancellation.Cancel(throwOnFirstException: false);
                },
                cancellationToken
            ).ConfigureAwait(false);
            await producer.ConfigureAwait(false);
            if (error is ExceptionDispatchInfo err)
            {
                err.Throw();
            }

            static async Task ProduceAsync(ILogger logger, AVFormatInputContext inCtx, ChannelWriter<AVPacket> writer, CancellationToken cancellationToken)
            {
                Exception? error = default;
                bool shouldStop = false;
                do
                {
                    var packet = AVPacket.CreatePacket();
                    try
                    {
                        var hasNextFrame = inCtx.ReadFrame(packet);
                        if (hasNextFrame)
                        {
                            while (!writer.TryWrite(packet))
                            {
                                await writer.WaitToWriteAsync(cancellationToken).ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            logger.LogPipelineDoneReadingNoMoreFrames();
                            shouldStop = true;
                        }
                    }
                    catch (Exception exn)
                    {
                        shouldStop = true;
                        if (exn is not OperationCanceledException)
                        {
                            logger.LogPipelineReadingFailed(exn);
                            error = exn;
                        }
                        else
                        {
                            logger.LogPipelineReadingCancelled();
                        }
                        await packet.DisposeAsync().ConfigureAwait(false);
                    }
                }
                while (!shouldStop);
                writer.TryComplete();
            }

            static async Task ConsumeAsync(ILogger logger, Demuxer consumer, ChannelReader<AVPacket> reader, Action<ExceptionDispatchInfo> notifyFailure, CancellationToken cancellationToken)
            {
                bool failed = false;
                await foreach (var packet in reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    if (!(failed || cancellationToken.IsCancellationRequested))
                    {
                        try
                        {
                            consumer.Consume(packet);
                        }
                        catch (Exception exn)
                        {
                            if (exn is not OperationCanceledException)
                            {
                                logger.LogPipelineWritingFailed(exn);
                                // NOTE: on processing exception we notify the invoker about the failure to cancel further
                                // reading but we still have to unref all the packets that are already queued!
                                notifyFailure(ExceptionDispatchInfo.Capture(exn));
                            }
                        }
                    }
                    packet.Unref();
                    await packet.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        // FLUSH BUFFERS ***********************************************************************************************
        demuxer.Flush();
        stream.Flush();

        static void ApplyVideoTransformation(
            AVFormatInputContext inCtx,
            AVFormatOutputContext outCtx,
            TransformationInfo transformationInfo)
        {
            if (outCtx.Flags.HasFlag(AVFormatFlags.AVFMT_GLOBALHEADER))
            {
                transformationInfo.EncoderContext.Flags |= AVCodecFlags.AV_CODEC_FLAG_GLOBAL_HEADER;
            }
            var inStream = inCtx.Streams[transformationInfo.InStreamIndex];
            var outStream = outCtx.NewStream(transformationInfo.EncoderContext);
            outStream.Duration = inStream.Duration;
            outStream.TimeBase = transformationInfo.EncoderContext.TimeBase;
            outStream.StartTime = inStream.StartTime;
        }

        static void ApplyAudioTransformation(
            AVFormatInputContext inCtx,
            AVFormatOutputContext outCtx,
            TransformationInfo transformationInfo)
        {
            var inStream = inCtx.Streams[transformationInfo.InStreamIndex];
            var outStream = outCtx.NewStream(transformationInfo.EncoderContext);
            outStream.CopyCodecParametersFrom(inStream.CodecParameters);
            outStream.Duration = inStream.Duration;
            outStream.TimeBase = inStream.TimeBase;
            outStream.StartTime = inStream.StartTime;
        }
    }

    private GraphConfiguration InitializeThumbnailGraph(
        AVCodecContext decoderContext,
        AVStreamView istream)
    {
        var graph = AVFilterGraph.Alloc();
        // NOTE: disposed by AVFilterGraph
        var buffersrc = graph.CreateBuffer("in", decoderContext, istream);
        // NOTE: disposed by AVFilterGraph
        var buffersink = graph.CreateBufferSink("out");
        // NOTE: disposed by AVFilterGraph
        var format = AVFilterContext.Create(
            filterName: "format",
            name: "format",
            graph: graph,
            "pix_fmts=yuvj422p"
        );
        var rotation = new List<AVFilterContext>();
        AddRotationFilters(graph, GetRotation(istream), rotation);
        AVFilterContext previous = buffersrc;
        foreach (var filter in rotation)
        {
            AVFilterContext.Link(previous, 0, filter, 0);
            previous = filter;
        }
        AVFilterContext.Link(previous, 0, format, 0);
        AVFilterContext.Link(format, 0, buffersink, 0);
        // VALIDATE ****************************************************************************************************
        graph.Configure();
        return new(graph, buffersrc, buffersink);
    }

    private TransformationInfo InitializeThumbnailTransformation(int inStreamIndex)
    {
        var inStream = InCtx.Streams[inStreamIndex];
        var timeBase = inStream.TimeBase;
        // VIDEO DECODER CONTEXT ***************************************************************************************
        // NOTE: disposed by Decoder
        var decoderContext = AVCodecContext.CreateDecoderContext(inStream);
        // FILTER GRAPH CONTEXT ****************************************************************************************
        // NOTE: disposed by GraphTransformation
        var graphConfiguration = InitializeThumbnailGraph(decoderContext, inStream);
        // VIDEO ENCODER CONTEXT ***************************************************************************************
        // NOTE: disposed by the Encoder
        using var encoderContext = AVCodecContext.CreateEncoderContext("mjpeg");
        var thumbnailSize = GetDisplaySize(decoderContext.Width, decoderContext.Height, GetRotation(inStream));
        encoderContext.Width = thumbnailSize.Width;
        encoderContext.Height = thumbnailSize.Height;
        encoderContext.CodedWidth = thumbnailSize.Width;
        encoderContext.CodedHeight = thumbnailSize.Height;
        encoderContext.TimeBase = inStream.TimeBase;
        encoderContext.PixelFormat = AVPixelFormat.AV_PIX_FMT_YUVJ422P;
        encoderContext.FieldOrder = decoderContext.FieldOrder;
        encoderContext.Flags |= AVCodecFlags.AV_CODEC_FLAG_QSCALE;
        encoderContext.GlobalQuality = /* FF_QP2LAMBDA */ 118 * 21;
        encoderContext.Debug = true;
        // CREATE TRANSFORMATION ***************************************************************************************
        return new TransformationInfo(
            inStreamIndex: inStreamIndex,
            decoderContext: decoderContext,
            graphConfiguration: graphConfiguration,
            encoderContext: encoderContext,
            outStreamIndex: 0,
            preOutTimeBase: timeBase
        );
    }

    private void WriteThumbnail(Stream stream, TimeSpan captureTime, CancellationToken cancellationToken = default)
    {
        if (VideoStreamIndex is not int inStreamIndex)
        {
            throw new NoVideoStreamException();
        }
        var inStream = InCtx.Streams[inStreamIndex];
        var timeBase = inStream.TimeBase;
        // FORMAT OUTPUT CONTEXT **************************************************************************************
        using var outCtx = AVFormatOutputContext.CreateOutputContext(
            format: AVOutputFormat.Guess(shortname: "image2pipe"),
            outputStream: stream
            // filename: "/tmp/out.jpg"
        );
        // VIDEO DECODER CONTEXT ***************************************************************************************
        using var decoderContext = AVCodecContext.CreateDecoderContext(inStream);
        // IMAGE ENCODER CONTEXT ***************************************************************************************
        using var encoderContext = AVCodecContext.CreateEncoderContext("mjpeg");
        var thumbnailSize = GetDisplaySize(decoderContext.Width, decoderContext.Height, GetRotation(inStream));
        encoderContext.Width = thumbnailSize.Width;
        encoderContext.Height = thumbnailSize.Height;
        encoderContext.CodedWidth = thumbnailSize.Width;
        encoderContext.CodedHeight = thumbnailSize.Height;
        encoderContext.TimeBase = inStream.TimeBase;
        encoderContext.PixelFormat = AVPixelFormat.AV_PIX_FMT_YUVJ422P;
        encoderContext.FieldOrder = decoderContext.FieldOrder;
        encoderContext.Flags |= AVCodecFlags.AV_CODEC_FLAG_QSCALE;
        encoderContext.GlobalQuality = /* FF_QP2LAMBDA */ 118 * 21;
        encoderContext.Debug = true;
        // GRAPH *******************************************************************************************************
        var gi = InitializeThumbnailGraph(decoderContext, inStream);
        var outStream = outCtx.NewStream(encoderContext);
        decoderContext.Open();
        encoderContext.Open();
        cancellationToken.ThrowIfCancellationRequested();
        // two decoder frames: the decoder unreferences the target frame on receive, so the last key frame before the
        // capture time is kept by decoding into the other one (fallback for videos without a key frame after the
        // capture time, e.g. videos shorter than the capture time)
        using var frameA = AVFrame.CreateFrame();
        using var frameB = AVFrame.CreateFrame();
        using var outFrame = AVFrame.CreateFrame();
        using var inPacket = AVPacket.CreatePacket();
        using var outPacket = AVPacket.CreatePacket();
        using var bsfPacket = AVPacket.CreatePacket();
        var inFrame = frameA;
        var keyFrame = frameB;
        var hasKeyFrame = false;
        var endOfInput = false;
        AVFrame? selected = null;
        while (selected is null)
        {
            if (InCtx.ReadFrame(inPacket))
            {
                if (inStreamIndex != inPacket.StreamIndex)
                {
                    inPacket.Unref();
                    continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                decoderContext.SendPacket(inPacket);
                inPacket.Unref();
            }
            else
            {
                // end of input: drain the frames still buffered by the decoder
                decoderContext.SendFlushPacket();
                endOfInput = true;
            }
            while (decoderContext.TryReceiveFrame(inFrame))
            {
                if (inFrame.PictureType != AVPictureType.AV_PICTURE_TYPE_I)
                {
                    inFrame.Unref();
                    continue;
                }
                var ts = inFrame.GetPresentationTimestamp(inStream);
                if (captureTime.Ticks <= ts.Ticks)
                {
                    selected = inFrame;
                    break;
                }
                // keep as fallback, decode into the previous key frame next
                (inFrame, keyFrame) = (keyFrame, inFrame);
                inFrame.Unref();
                hasKeyFrame = true;
            }
            if (selected is null && endOfInput)
            {
                // no key frame at or after the capture time (e.g. the video is shorter): use the last one
                selected = hasKeyFrame
                    ? keyFrame
                    : throw new InvalidOperationException("No key frame found in the video stream.");
            }
        }
        // ENCODE ******************************************************************************************************
        gi.Src.AddFrame(selected);
        if (!gi.Sink.TryGetFrame(outFrame))
        {
            throw new InvalidOperationException("Failed to transform frame.");
        }
        outCtx.WriteHeader();
        encoderContext.SendFrame(outFrame);
        while (encoderContext.TryReceivePacket(outPacket))
        {
            using var mjpeg2jpeg = AVBSFContext.AllocContext("mjpeg2jpeg");
            mjpeg2jpeg.CopyInParametersFrom(outStream.CodecParameters);
            mjpeg2jpeg.Init();
            mjpeg2jpeg.SendPacket(outPacket);
            if (!mjpeg2jpeg.TryReceivePacket(bsfPacket))
            {
                throw new InvalidOperationException("Failed to receive packet from mjpeg2jpeg.");
            }
            bsfPacket.StreamIndex = outStream.Index;
            bsfPacket.Position = -1;
            outCtx.InterleavedWriteFrame(bsfPacket);
            bsfPacket.Unref();
            mjpeg2jpeg.SendFlushPacket();
            outPacket.Unref();
        }
        outFrame.Unref();
        outCtx.InterleavedFlush();
        outCtx.WriteTrailer();
    }

    public ValueTask WriteThumbnailAsync(Stream stream, TimeSpan captureTime, CancellationToken cancellationToken = default)
    {
        WriteThumbnail(stream, captureTime, cancellationToken);
        return default;
    }
}