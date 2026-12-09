namespace RecurOpus.Models;

public record ConversionParams(
    string FfmpegPath,
    string OpusencPath,
    string InputPath,
    string OutputPath,
    int Bitrate);
