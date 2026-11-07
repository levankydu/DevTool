using PathwayDevTool.Models;

namespace PathwayDevTool.Services.Detection;

public interface IProjectDetector
{
    List<ProjectGroup> Detect(string solutionPath);
}
