using System.Diagnostics.CodeAnalysis;
using DwgViewer.Dtos;

namespace DwgViewer.Mapping;

public interface IDwgMapper
{
    DwgDocumentDto Map(string dwgFilePath, IProgress<MapperProgress> progress);
}

[ExcludeFromCodeCoverage(Justification = "單純的資料結構，沒有邏輯需要測試")]
public sealed record MapperProgress(double Fraction, string Phase);
