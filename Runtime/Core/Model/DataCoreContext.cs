namespace AroAro.DataCore.Model
{
    /// <summary>Entry point spelled as in SPEC §22: <c>var dc = DataCoreContext.Create();</c></summary>
    public static class DataCoreContext
    {
        public static DataContext Create(DataContextOptions options = null) => DataContext.Create(options);
    }
}
