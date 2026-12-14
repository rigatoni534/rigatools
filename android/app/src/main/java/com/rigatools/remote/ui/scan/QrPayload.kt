package com.rigatools.remote.ui.scan

import com.rigatools.remote.protocol.Protocol

/**
 * A pairing code read from a QR code.
 *
 * The desktop app puts the bare 26-character token in its QR code
 * (`MainWindow.xaml.cs`: `QrImage.Source = CreateQrImage(_token)`), so a plain
 * token is the format that matters. A `rigatools://` URL that also carries the
 * address is accepted too, in case a later desktop build adds one.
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
        val authorityHost = authority.substringBefore(':')
            .takeIf { it.isNotEmpty() && !it.equals("pair", true) }
        val hostText = namedHost ?: authorityHost
        val host = hostText?.let { hostOrNull(it) }
        if (hostText != null && host == null) return null

        val namedPort = params["port"]?.takeIf { it.isNotEmpty() }
        val authorityPort = if (authority.equals("pair", true)) {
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
