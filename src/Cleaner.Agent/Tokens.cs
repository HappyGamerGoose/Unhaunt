using System.Text;

namespace Cleaner.Agent;

/// <summary>A careful guess: 3.3 bytes a token is on the high side for English, and about right for names, numbers and JSON.</summary>
public static class Tokens
{
    public static int Of(string text) => (int)Math.Ceiling(Encoding.UTF8.GetByteCount(text) / 3.3);
    public static int Of(IEnumerable<string> texts) => texts.Sum(t => Of(t) + 1);
}
