namespace Echo;

public static class Dependency
{
    public static string Version => typeof(Dependency).Assembly.GetName().Version!.ToString();
}
