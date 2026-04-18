using PathwayDevTool.Models;

namespace PathwayDevTool.Services;

public interface IProjectDetector
{
    List<AppData> Detect(string solutionPath);
}
