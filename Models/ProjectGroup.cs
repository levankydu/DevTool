namespace PathwayDevTool.Models
{
    public class ProjectGroup
    {
        public ProjectType Type { get; set; }
        public List<Microservice>? Projects { get; set; }
    }
    public enum ProjectType
    {
        Microservice,
        Gateway,
        Web,
        WebConfig
    }
}
