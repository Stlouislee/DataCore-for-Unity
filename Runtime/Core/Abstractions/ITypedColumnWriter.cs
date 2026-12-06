#pragma warning disable CS0618 // legacy API (obsolete since 0.12.0) used by legacy code
using System.Collections.Generic;

namespace AroAro.DataCore
{
    /// <summary>
    /// Implemented by a dataset that can store a column of any <see cref="ColumnType"/>, not only
    /// numbers and text.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="ITabularDataset"/> offers <c>AddNumericColumn</c> and <c>AddStringColumn</c> and
    /// nothing else, which was sufficient while <see cref="ColumnType.Boolean"/> and
    /// <see cref="ColumnType.DateTime"/> could not be produced by any import path. Now that they
    /// can, a computed date has to be storable as a date: writing it as ISO text would look right
    /// and then quietly fail to work with <c>GroupKey.ByDate</c>, temporal axes, or date predicates
    /// — losing the capability precisely where a user would most expect it, having just built the
    /// column for that purpose.
    /// </para>
    /// <para>
    /// Optional, and matching the pattern already used for aggregate and statistics pushdown, so
    /// that adding it breaks no existing implementation. A caller that finds it absent falls back
    /// to text and should say so rather than pretend the column is typed.
    /// </para>
    /// </remarks>
    public interface ITypedColumnWriter
    {
        /// <summary>
        /// Stores a column of the given type.
        /// </summary>
        /// <param name="name">The column name.</param>
        /// <param name="type">The type to store it as.</param>
        /// <param name="values">
        /// One value per row, already of the matching CLR type — <see cref="double"/>,
        /// <see cref="string"/>, <see cref="bool"/> or <see cref="System.DateTime"/> — with
        /// <c>null</c> for a missing value.
        /// </param>
        /// <returns>
        /// <c>false</c> when this dataset cannot store that type, so the caller can fall back.
        /// Must not partially write and then return <c>false</c>.
        /// </returns>
        bool TryAddTypedColumn(string name, ColumnType type, IReadOnlyList<object> values);
    }
}
