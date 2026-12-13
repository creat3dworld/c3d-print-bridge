// Internal preview module. AI is suggest-only; human confirmation is required.
namespace C3DBridge.PrioritiesPreview;

public sealed record QualityEvidence(bool FirstLayerOk, bool BedClearBefore, bool FinishedPhoto,
    bool DimensionsChecked, bool SurfaceOk, bool AiSuggestsReject, bool HumanConfirmed);
public sealed record QualityGrade(string Grade, bool CanShip, IReadOnlyList<string> Reasons);

public static class QualityGrading
{
    public static QualityGrade Grade(QualityEvidence e)
    {
        var reasons = new List<string>();
        if (!e.BedClearBefore) reasons.Add("Bed was not confirmed clear before print.");
        if (!e.FirstLayerOk) reasons.Add("First layer not OK.");
        if (!e.FinishedPhoto) reasons.Add("Finished photo evidence missing.");
        if (!e.DimensionsChecked) reasons.Add("Dimensions not checked.");
        if (!e.SurfaceOk) reasons.Add("Surface quality not OK.");
        if (e.AiSuggestsReject) reasons.Add("AI suggests reject (suggest-only; human decides).");
        if (!e.HumanConfirmed) reasons.Add("Human confirmation required before shipping.");
        var hardFail = !e.FirstLayerOk || !e.SurfaceOk;
        var grade = hardFail ? "reject" : reasons.Count == 0 ? "A" : "B";
        var canShip = grade != "reject" && e.HumanConfirmed && e.FinishedPhoto;
        if (reasons.Count == 0) reasons.Add("All evidence present and human confirmed.");
        return new(grade, canShip, reasons);
    }
}
