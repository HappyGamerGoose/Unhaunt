using System.Net;
using Cleaner.Fakes;

// FakeModel [seconds to run] [milliseconds per answer] [answers before it fails]
var seconds = args.Length > 0 ? int.Parse(args[0]) : 300;
var delay = args.Length > 1 ? int.Parse(args[1]) : 200;
var good = args.Length > 2 ? int.Parse(args[2]) : int.MaxValue;
using var server = new FakeServer(new CarefulModel()) { Delay = TimeSpan.FromMilliseconds(delay), Status = n => n <= good ? HttpStatusCode.OK : HttpStatusCode.InternalServerError };
Console.WriteLine(server.Address);
Thread.Sleep(TimeSpan.FromSeconds(seconds));
Console.WriteLine($"{server.Bodies.Count} requests, the largest {server.Bodies.Select(b => b.Length).DefaultIfEmpty().Max():N0} characters");
