using NUnit.Framework;
using TShockAPI;

namespace TShockLauncher.Tests;

public class ProxyDetectorTests
{
	[TestCase("PUB", true)]
	[TestCase("WEB", true)]
	[TestCase("TOR", true)]
	[TestCase("tor", true)]
	[TestCase("VPN", false)]
	[TestCase("DCH", false)]
	[TestCase("RES", false)]
	[TestCase("-", false)]
	[TestCase("", false)]
	public void TestProxyTypes(string proxyType, bool expected)
	{
		Assert.That(ProxyDetector.IsProxyType(proxyType), Is.EqualTo(expected));
	}

	[Test]
	public void TestKeylessProxyResponse()
	{
		var ok = ProxyDetector.ParseApiResponse("{\"ip\":\"1.0.19.98\",\"is_proxy\":true}", out var isProxy);
		Assert.That(ok, Is.True);
		Assert.That(isProxy, Is.True);
	}

	[Test]
	public void TestKeylessNonProxyResponse()
	{
		var ok = ProxyDetector.ParseApiResponse("{\"ip\":\"8.8.8.8\",\"is_proxy\":false}", out var isProxy);
		Assert.That(ok, Is.True);
		Assert.That(isProxy, Is.False);
	}

	[Test]
	public void TestProxyTypeOverridesFlag()
	{
		var ok = ProxyDetector.ParseApiResponse("{\"is_proxy\":true,\"proxy\":{\"proxy_type\":\"VPN\"}}", out var isProxy);
		Assert.That(ok, Is.True);
		Assert.That(isProxy, Is.False);

		ok = ProxyDetector.ParseApiResponse("{\"is_proxy\":true,\"proxy\":{\"proxy_type\":\"TOR\"}}", out isProxy);
		Assert.That(ok, Is.True);
		Assert.That(isProxy, Is.True);
	}

	[Test]
	public void TestErrorResponseIsNotAProxy()
	{
		var ok = ProxyDetector.ParseApiResponse("{\"error\":{\"error_code\":10000,\"error_message\":\"Invalid API key.\"}}", out var isProxy);
		Assert.That(ok, Is.False);
		Assert.That(isProxy, Is.False);
	}
}
