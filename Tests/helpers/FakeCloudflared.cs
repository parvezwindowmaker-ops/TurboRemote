using System;
using System.Threading;

// Stands in for cloudflared.exe, so no test opens a real tunnel. Prints what the real one prints: for a quick tunnel
// its random address, for a tunnel with a token (environment variable TUNNEL_TOKEN) that it is connected. Then it
// waits until it is killed, or ends after FAKE_CLOUDFLARED_LIFE_MS.
class FakeCloudflared
{
    static int Main(string[] args)
    {
        string token = Environment.GetEnvironmentVariable("TUNNEL_TOKEN");
        bool quick = Array.IndexOf(args, "--url") >= 0;
        Console.Error.WriteLine("2026-12-20T10:00:00Z INF Thank you for trying Cloudflare Tunnel. https://developers.cloudflare.com/");
        if (quick)
        {
            Console.Error.WriteLine("2026-12-20T10:00:01Z INF Requesting new quick Tunnel on api.trycloudflare.com (https://api.trycloudflare.com)...");
            Console.Error.WriteLine("2026-12-20T10:00:02Z INF |  https://four-random-test-words.trycloudflare.com                              |");
        }
        else if (token == "good-token") Console.Error.WriteLine("2026-12-20T10:00:02Z INF Registered tunnel connection connIndex=0 location=xyz protocol=quic");
        else
        {
            Console.Error.WriteLine("2026-12-20T10:00:02Z ERR Provided Tunnel token is not valid.");
            return 1;
        }
        int life;
        Thread.Sleep(int.TryParse(Environment.GetEnvironmentVariable("FAKE_CLOUDFLARED_LIFE_MS"), out life) ? life : Timeout.Infinite);
        return 0;
    }
}
