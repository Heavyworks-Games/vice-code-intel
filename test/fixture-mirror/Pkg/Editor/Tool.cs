namespace Editor
{
    public sealed class Tool
    {
        public int Size(Lib.Road r) => Extra.Twice(r.Size);

        // a nullable warning: a warning in Unity, whatever the repository's Directory.Build.props says
        public int Length(string? s) => s.Length;
    }
}
