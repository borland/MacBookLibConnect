// Ported from src/AuxLib.core/IInteractionCallback.cs — verbatim (plus "#nullable disable"; original BOM not carried over).
#nullable disable
namespace core.audiamus.aux {
  public interface IInteractionCallback<T, out TResult> {
    TResult Interact (T value);
  }
}
