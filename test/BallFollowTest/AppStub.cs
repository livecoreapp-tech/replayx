namespace GamingApp
{
    /// <summary>
    /// Teststub: App.xaml.cs wordt niet in de test gelinkt, maar productcode (BallFollow)
    /// loggt via App.Log. Hier worden die regels doorgeschakeld naar de console.
    /// </summary>
    public static class App
    {
        public static void Log(string tag, string message)
            => System.Console.WriteLine($"  [{tag}] {message}");
    }
}
