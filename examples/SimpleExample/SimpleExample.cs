/**
 * FCS Simple Example - Quick Start
 *
 * Minimal example to get started with FCS WebSocket.
 * Just prints price updates for Bitcoin.
 * Run: dotnet run
 */

using System;
using System.Text.Json;
using FcsApi;

class Program
{
    static void Main(string[] args)
    {
        Console.WriteLine("FCS WebSocket - Simple Example");
        Console.WriteLine("Press Ctrl+C to stop\n");

        using var client = new FcsClient("fcs_socket_demo");

        client.OnConnected += () =>
        {
            Console.WriteLine("Connected to FCS WebSocket!");
            Console.WriteLine("Subscribing to BTCUSDT...\n");
            client.Join("BINANCE:BTCUSDT", "1D");
        };

        client.OnMessage += (data) =>
        {
            var type = data.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "price")
            {
                var symbol = data.TryGetProperty("symbol", out var s) ? s.GetString() : "";
                var price = "";
                if (data.TryGetProperty("prices", out var prices))
                    price = prices.TryGetProperty("c", out var c) ? c.ToString() : "";
                Console.WriteLine($"{symbol}: ${price}");
            }
        };

        Console.CancelKeyPress += (sender, e) =>
        {
            e.Cancel = true;
            Console.WriteLine("\nDisconnecting...");
            client.Disconnect();
            Environment.Exit(0);
        };

        client.Connect();
        client.RunForever();
    }
}
