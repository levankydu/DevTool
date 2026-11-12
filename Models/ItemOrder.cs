namespace PathwayDevTool.Models
{
    /// <summary>
    /// The order the user gave the Services and Frontend lists by dragging (names, first = top), saved in
    /// <c>item-order.json</c>. A list that was never dragged stays empty and keeps its default order (services A→Z,
    /// frontends in detection order); a name that is not listed (a new service) comes after the listed ones.
    /// </summary>
    public class ItemOrder
    {
        /// <summary>The COLLECTION section of the Services page.</summary>
        public List<string> Collection { get; set; } = [];

        /// <summary>The OTHER SERVICES section of the Services page.</summary>
        public List<string> Others { get; set; } = [];

        public List<string> Frontend { get; set; } = [];
    }
}
