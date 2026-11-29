package net.oxog.phonebox.deskpanel

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Test

class RemoteAutoConnectTest {

    @Test
    fun mergeHostListsPrioritizesTailscaleAndDeduplicates() {
        val merged = AgentLink.mergeHostLists(
            listOf(" 192.168.1.40 ", "100.64.0.10", ""),
            listOf("100.64.0.10", "172.20.10.2", "192.168.1.40")
        )
        assertEquals(listOf("100.64.0.10", "192.168.1.40", "172.20.10.2"), merged)
    }

    @Test
    fun parsePairingConfigJsonNormalizesFingerprintAndIgnoresNullRelay() {
        val json = """
            {
              "pc": "MY-LAPTOP",
              "port": 8766,
              "fingerprint": "AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99",
              "token": "test-secret-token-123456",
              "tailscaleIps": ["100.64.0.10"],
              "hosts": ["172.20.10.2", "100.64.0.10"],
              "relayUrl": null,
              "relayRoom": null
            }
        """.trimIndent()
        val parsed = AgentLink.parsePairingConfigJson(json)
        assertNotNull(parsed)
        assertEquals("MY-LAPTOP", parsed!!.name)
        assertEquals(8766, parsed.port)
        assertEquals("aabbccddeeff00112233445566778899aabbccddeeff00112233445566778899", parsed.fingerprint)
        assertEquals("test-secret-token-123456", parsed.token)
        assertEquals(listOf("100.64.0.10", "172.20.10.2"), parsed.hosts)
        assertEquals("", parsed.relayUrl)
        assertEquals("", parsed.relayRoom)
    }

    @Test
    fun parsePairingConfigJsonRejectsMissingTokenOrBadFingerprintUnlessRelayOnly() {
        val badFp = """{"token":"abc","hosts":["100.64.0.10"],"fingerprint":"short"}"""
        assertNull(AgentLink.parsePairingConfigJson(badFp))

        val noToken = """{"fingerprint":"${"a".repeat(64)}","hosts":["100.64.0.10"]}"""
        assertNull(AgentLink.parsePairingConfigJson(noToken))

        val relayOnly = """{"pc":"MyLaptop","token":"tok123","relayUrl":"wss://relay.example.com","relayRoom":"room1"}"""
        val okRelay = AgentLink.parsePairingConfigJson(relayOnly)
        assertNotNull(okRelay)
        assertEquals("0".repeat(64), okRelay!!.fingerprint)
        assertEquals("wss://relay.example.com", okRelay.relayUrl)
    }

    @Test
    fun orderHostsWithLanReachabilityPrefersReachableLanOverTailscale() {
        java.net.ServerSocket(0, 1, java.net.InetAddress.getByName("127.0.0.1")).use { server ->
            val port = server.localPort
            val ordered = AgentLink.orderHostsWithLanReachability(
                hosts = listOf("100.64.0.10", "192.0.2.99", "127.0.0.1"),
                port = port,
                probeMs = 150
            )
            assertEquals(listOf("127.0.0.1", "100.64.0.10", "192.0.2.99"), ordered)
        }
    }
}
