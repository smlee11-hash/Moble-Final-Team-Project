using System.Net;
using MQTTnet.Server;

if (args.Length != 1 || !int.TryParse(args[0], out int port) || port is < 1024 or > 65535)
    return 2;

var factory = new MqttServerFactory();
using var server = factory.CreateMqttServer(factory.CreateServerOptionsBuilder()
    .WithDefaultEndpoint()
    .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
    .WithDefaultEndpointBoundIPV6Address(IPAddress.IPv6Loopback)
    .WithDefaultEndpointPort(port)
    .Build());
try
{
    await server.StartAsync();
    Console.WriteLine("READY");
    // The R5 parent owns this pipe. EOF also stops the broker if the parent exits.
    await Console.In.ReadLineAsync();
    await server.StopAsync();
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
