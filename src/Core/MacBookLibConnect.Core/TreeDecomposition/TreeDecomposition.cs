// Ported from src/TreeDecomposition.core/TreeDecomposition.cs — deviations (plan Task 7a,
// 2026-12-12; standing rule from plan Task 11: "keep only if it survives trimming, else
// stub Dump"):
// 1. STUBBED Dump. The original reflection engine (property/interface walk via
//    o.GetType().GetProperties(), ifcType.GetProperties(), dumpCollection item-type
//    reflection via GetInterfaces/GetGenericTypeDefinition/GetGenericArguments, attribute
//    inheritance via DeclaringType.GetInterfaces()/GetProperty(String,Type)) emitted
//    IL2070/IL2075 warnings at Native-AOT publish and CANNOT be made trim-safe by
//    DynamicallyAccessedMembers annotation propagation: the dump entry point takes
//    `object o`, and neither Object.GetType() nor MemberInfo.DeclaringType nor LINQ over
//    runtime-obtained interface paths carries member annotations (confirmed by the baseline
//    warning text, 2026-12-12: "The return value of method 'System.Object.GetType()' does
//    not have matching annotations"). Annotating internal helpers would merely relocate
//    IL2072/IL2075 to the public Dump callers — exactly what the rule forbids. Per the
//    rule: Dump is stubbed to a minimal trim-safe fallback (one line per object:
//    "<caption-or-TypeName>: <value>"). Dump is settings-dump logging only and had zero
//    callers in the ported repo. The public API shape is unchanged (TreeDecomposition.
//    DescriptionMarker, TreeDecompositionExtension.Dump variants, EDumpFlags, Indent,
//    IPrimitiveTypes/AbstractPrimitiveTypes/NoPrimitiveTypes, ToStringConverter, the
//    CustomAttributes). The full engine remains in the read-only reference repo
//    (/Users/orion/PersonalDev/BookLibConnect/src/TreeDecomposition.core/) should a future
//    task ever need it — it would require an annotation-carrying API (e.g. a generic
//    Dump<[DynamicallyAccessedMembers(...)] T> entry point), not object-typed reflection.
// 2. TypeExtension.cs DELETED with the engine: GetInterfaceHierarchy/ToHierarchyString/
//    findLeaves/sort were engine-only (its GetInterfaces reflection was IL2070 too), and
//    nothing outside the engine called them (grep-verified 2026-12-12).
// 3. CustomAttributes.cs: ToStringAttribute ctor parameter annotated
//    [DynamicallyAccessedMembers(PublicParameterlessConstructor)] — its
//    Activator.CreateInstance was IL2067; the annotation is satisfied by the typeof()
//    attribute argument (verified warning-free at Native-AOT publish, 2026-12-12; same
//    pattern proven by a scratch AOT probe). Behavior unchanged for preserved converter
//    types; nothing reads Converter at runtime anymore (the engine that read it is gone).
// Plus "#nullable disable"; original BOM not carried over.
#nullable disable
using System;
using System.IO;

namespace core.audiamus.aux.diagn {

  public static class TreeDecomposition {
    /// <summary>
    /// Custom marker/separator for description text. Will use default if <c>null</c>.
    /// </summary>
    public static string DescriptionMarker { get; set; }
  }


  /// <summary>
  /// <para>Decomposition of specified object into a text tree.</para>
  /// <para>Iterates public properties in specified object.
  /// One property name/value pair per text line.
  /// Hierarchy levels are determined by property type.
  /// Primitive types are written to the same hierarchy level.
  /// Non-primitive types are written to the next lower hierarchy level, working recursively.
  /// As an option, properties can additionally be grouped by implemented interfaces and their hierarchy.
  /// Hierarchy levels are indicated through indentation.
  /// Collections are decomposed by item, iterating <see cref="System.Collections.IEnumerable"/>.
  /// Custom primitive types can be set by providing a generic argument, implementing <see cref="IPrimitiveTypes"/>.</para>
  /// <para>Built-in primitive types as per definition here are not only the scalar types (int, double etc)
  /// but also string, enum, and - important - all other .Net framework types in the System namespaces.
  /// (The purpose of this facility is to decompose user types, not system types.)
  /// Built-in primitive type handling can be overridden
  /// by custom primimitive types.</para>
  /// <para>Note: <see cref="AbstractPrimitiveTypes"/> can be used as a base class to implement <see cref="IPrimitiveTypes"/>.</para>
  /// <para>Properties can be annotated with attributes. Recognized attributes are:</para>
  /// <list type="bullet">
  /// <item><see cref="System.ComponentModel.DescriptionAttribute"/>to describe a property, must be activated with <see cref="EDumpFlags.inclDesc"/></item>
  /// <item><see cref="System.ComponentModel.BrowsableAttribute"/>to hide a property, if set to <c>false</c>.</item>
  /// <item><see cref="System.ComponentModel.DisplayNameAttribute"/>to override the property name.</item>
  /// <item><see cref="DisplayItemNameAttribute"/>to override the item name in a collection.</item>
  /// <item><see cref="TextFormatAttribute"/>to specify a format string.</item></list>
  /// <item><see cref="ToStringAttribute"/>to specify a custom ToString() method with a type converter derived from <see cref="ToStringConverter"/>.</item></list>
  /// <para>To be used as a singleton from extension methods, see <see cref="TreeDecompositionExtension"/> for details.</para>
  /// <para>NOTE (Task 7a): the reflection engine described above is STUBBED — Dump writes a
  /// single minimal trim-safe line per object. See the file header for the reasoning and the
  /// reference-repo location of the original engine.</para>
  /// </summary>
  /// <typeparam name="T">Additional primitive types, implementing <see cref="IPrimitiveTypes"/></typeparam>
  internal class TreeDecomposition<T>
    where T : IPrimitiveTypes, new() {

    static TreeDecomposition<T> __default;

    public static TreeDecomposition<T> Default {
      get {
        if (__default is null)
          __default = new TreeDecomposition<T> ();
        return __default;
      }
    }

    private TreeDecomposition () { }

    /// <summary>
    /// Dumps the specified object as a text tree. Will be used recursively.
    /// </summary>
    /// <param name="o">The object to dump.</param>
    /// <param name="tw">The TextWriter output.</param>
    /// <param name="ind">The indentation.</param>
    /// <param name="falgs">The output modifier flags.</param>
    /// <param name="caption">The optional caption for this indentation level.</param>
    /// <remarks>
    /// Task 7a stub (file header deviation 1): minimal trim-safe fallback — writes one line
    /// "<paramref name="ind"/><paramref name="caption"/>-or-<c>o.GetType ().Name</c>: o"
    /// (or nothing for null), instead of the original reflective property tree. No reflection
    /// over un-annotated runtime types, so it is trim/AOT-clean by construction.
    /// </remarks>
    public void Dump (object o, TextWriter tw, Indent ind, EDumpFlags flags = default, string caption = null) {
      if (o is null)
        return;
      string name = caption ?? o.GetType ().Name;
      tw.WriteLine ($"{ind}{name}: {o}");
    }
  }
}