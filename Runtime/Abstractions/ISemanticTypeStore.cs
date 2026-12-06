namespace AroAro.DataCore
{
    /// <summary>
    /// Implemented by a dataset that can remember what a user said a column means.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="SemanticTypeRegistry.Detect"/> guesses from a column's name, its storage type and
    /// its observed range. It will sometimes be wrong — a column called <c>rate</c> might be a
    /// interest rate or a heart rate, and no amount of pattern matching settles it. The whole
    /// justification for guessing openly rather than silently is that a person can correct it, and
    /// that justification is empty unless the correction is possible and sticks.
    /// </para>
    /// <para>
    /// Persisted alongside the column's storage type, so a correction survives the session that made
    /// it. A user who has to re-explain their data every time they open it will stop correcting it
    /// and start distrusting every number instead.
    /// </para>
    /// <para>
    /// Optional, following the same pattern as aggregate, statistics and typed-column pushdown, so
    /// existing implementations are unaffected.
    /// </para>
    /// </remarks>
    public interface ISemanticTypeStore
    {
        /// <summary>
        /// Records what a column means, overriding detection from now on.
        /// </summary>
        /// <param name="column">The column.</param>
        /// <param name="semantic">
        /// The meaning. Pass <see cref="SemanticType.Unknown"/> to clear the override and return the
        /// column to automatic detection.
        /// </param>
        /// <returns><c>false</c> when there is no such column.</returns>
        bool SetColumnSemantic(string column, SemanticType semantic);

        /// <summary>
        /// The meaning a user assigned to a column, if any.
        /// </summary>
        /// <returns><c>false</c> when the column has no override and detection should decide.</returns>
        bool TryGetColumnSemantic(string column, out SemanticType semantic);
    }
}
