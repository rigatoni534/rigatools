package com.rigatools.remote.ui.scan

import com.rigatools.remote.protocol.Protocol

/**
 * A pairing code read from a QR code.
 *
 * The desktop app writes `rigatools://connect?host=<ip>&port=<port>&token=<token>`
 * (`PairingPayload.cs` on the windows branch). It leaves `host` out when the server
 * is not running, so the token alone must still be accepted. A bare 26-character
 * token is accepted too, for older QR codes.
 */
data class RigatoolsCode(
    val token: String,
    val host: String? = null,
    val port: Int? = null,
)

object QrPayload {
    private const val SCHEME = "rigatools://"
    private const val MAX_LENGTH = 512
    private val HOST = Regex("^[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?$")
    private val RESERVED_AUTHORITIES = setOf("connect", "pair")

    /** Returns null for anything that is not a Rigatools code. */
    fun parse(raw: String): RigatoolsCode? {
        val text = raw.trim()
        if (text.isEmpty() || text.length > MAX_LENGTH) return null
        if (text.startsWith(SCHEME, ignoreCase = true)) {
            return parseUri(text.substring(SCHEME.length))
        }
        val token = tokenOrNull(text) ?: return null
        return RigatoolsCode(token = token)
    }

    private fun parseUri(rest: String): RigatoolsCode? {
        val withoutFragment = rest.substringBefore('#')
        val address = withoutFragment.substringBefore('?')
        val params = withoutFragment.substringAfter('?', "")
            .split('&')
            .mapNotNull { part ->
                if (!part.contains('=')) return@mapNotNull null
                val key = part.substringBefore('=').trim().lowercase()
                val value = part.substringAfter('=').trim()
                if (key.isEmpty()) null else key to value
            }
            .toMap()

        val segments = address.split('/').filter { it.isNotEmpty() }
        val authority = segments.firstOrNull().orEmpty()
        val pathToken = segments.drop(1).lastOrNull()
        val token = tokenOrNull(params["token"].orEmpty())
            ?: tokenOrNull(pathToken.orEmpty())
            ?: return null

        val namedHost = params["host"]?.takeIf { it.isNotEmpty() }
        // The authority is a host unless it is one of the reserved words this app writes.
        val authorityHost = authority.substringBefore(':')
            .takeIf { it.isNotEmpty() && it.lowercase() !in RESERVED_AUTHORITIES }
        val hostText = namedHost ?: authorityHost
        val host = hostText?.let { hostOrNull(it) }
        if (hostText != null && host == null) return null

        val namedPort = params["port"]?.takeIf { it.isNotEmpty() }
        val authorityPort = if (authority.lowercase() in RESERVED_AUTHORITIES) {
            null
        } else {
            authority.substringAfter(':', "").takeIf { it.isNotEmpty() }
        }
        val portText = namedPort ?: authorityPort
        val port = portText?.let { text ->
            text.toIntOrNull()?.takeIf { it in 1..65535 } ?: return null
        }

        return RigatoolsCode(token = token, host = host, port = port)
    }

    private fun tokenOrNull(value: String): String? = value.trim().takeIf { Protocol.isTokenShape(it) }

    private fun hostOrNull(value: String): String? = value.trim().takeIf { HOST.matches(it) }
}
