package com.rigatools.remote.ui.scan

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class QrPayloadTest {

    private val token = "k7m2q4x3b5d6f7h2j4l6n2p4rt"

    @Test
    fun `a bare token is the desktop format`() {
        assertEquals(RigatoolsCode(token = token), QrPayload.parse(token))
        assertEquals(RigatoolsCode(token = token), QrPayload.parse("  $token\n"))
    }

    @Test
    fun `a rigatools url carries the address in the authority`() {
        val code = QrPayload.parse("rigatools://100.101.102.103:6767?token=$token")
        assertEquals(RigatoolsCode(token = token, host = "100.101.102.103", port = 6767), code)
    }

    @Test
    fun `the desktop payload fills host port and token`() {
        val code = QrPayload.parse(
            "rigatools://connect?host=100.104.216.25&port=6767&token=$token",
        )
        assertEquals(RigatoolsCode(token = token, host = "100.104.216.25", port = 6767), code)
    }

    @Test
    fun `the desktop payload without a host keeps the token only`() {
        val code = QrPayload.parse("rigatools://connect?port=6767&token=$token")
        assertEquals(RigatoolsCode(token = token, port = 6767), code)
    }

    @Test
    fun `a rigatools url carries the address as query fields`() {
        val code = QrPayload.parse("rigatools://pair?host=pc.example.com&port=6767&token=$token")
        assertEquals(RigatoolsCode(token = token, host = "pc.example.com", port = 6767), code)
    }

    @Test
    fun `a rigatools url may put the token in the path`() {
        val code = QrPayload.parse("rigatools://100.101.102.103:6767/$token")
        assertEquals(RigatoolsCode(token = token, host = "100.101.102.103", port = 6767), code)
    }

    @Test
    fun `a url without an address keeps only the token`() {
        assertEquals(RigatoolsCode(token = token), QrPayload.parse("rigatools://pair?token=$token"))
    }

    @Test
    fun `other codes are rejected`() {
        assertNull(QrPayload.parse(""))
        assertNull(QrPayload.parse("https://example.com"))
        assertNull(QrPayload.parse("WIFI:S:Home;T:WPA;P:secret;;"))
        assertNull(QrPayload.parse("hello"))
        assertNull(QrPayload.parse("rigatools://100.101.102.103:6767"))
    }

    @Test
    fun `a token of the wrong shape is rejected`() {
        assertNull(QrPayload.parse(token.dropLast(1)))
        assertNull(QrPayload.parse(token.uppercase()))
        assertNull(QrPayload.parse(token.replace('k', '1')))
        assertNull(QrPayload.parse("rigatools://100.101.102.103:6767?token=short"))
    }

    @Test
    fun `a bad address or port is rejected`() {
        assertNull(QrPayload.parse("rigatools://bad host:6767?token=$token"))
        assertNull(QrPayload.parse("rigatools://100.101.102.103:0?token=$token"))
        assertNull(QrPayload.parse("rigatools://100.101.102.103:70000?token=$token"))
        assertNull(QrPayload.parse("rigatools://pair?host=bad host&token=$token"))
    }
}
