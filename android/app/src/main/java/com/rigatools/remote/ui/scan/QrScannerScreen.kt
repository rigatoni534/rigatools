@file:OptIn(ExperimentalMaterial3Api::class, ExperimentalMaterial3ExpressiveApi::class)

package com.rigatools.remote.ui.scan

import android.Manifest
import android.app.Activity
import android.content.Context
import android.content.ContextWrapper
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.provider.Settings
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.camera.core.Camera
import androidx.camera.core.CameraSelector
import androidx.camera.core.ExperimentalGetImage
import androidx.camera.core.ImageAnalysis
import androidx.camera.core.ImageProxy
import androidx.camera.core.Preview
import androidx.camera.core.TorchState
import androidx.camera.lifecycle.ProcessCameraProvider
import androidx.camera.view.PreviewView
import androidx.compose.animation.core.LinearEasing
import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.Button
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.ExperimentalMaterial3ExpressiveApi
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.PathFillType
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.core.app.ActivityCompat
import androidx.core.content.ContextCompat
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.google.mlkit.vision.barcode.BarcodeScannerOptions
import com.google.mlkit.vision.barcode.BarcodeScanning
import com.google.mlkit.vision.barcode.common.Barcode
import com.google.mlkit.vision.common.InputImage
import com.rigatools.remote.R
import com.rigatools.remote.ui.theme.LocalAnimationsEnabled
import kotlin.math.min

/**
 * Full-screen pairing scanner. The camera opens only after the user allows it, and
 * CameraX closes it when the app is backgrounded or this screen leaves the composition.
 */
@Composable
fun QrScannerScreen(
    onClose: () -> Unit,
    onScanned: (RigatoolsCode) -> Unit,
) {
    val context = LocalContext.current
    var granted by rememberSaveable { mutableStateOf(context.hasCameraPermission()) }
    var blocked by rememberSaveable { mutableStateOf(false) }
    val permissionLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestPermission(),
    ) { allowed ->
        granted = allowed
        if (!allowed) {
            val activity = context.findActivity()
            blocked = activity != null &&
                !ActivityCompat.shouldShowRequestPermissionRationale(
                    activity,
                    Manifest.permission.CAMERA,
                )
        }
    }

    if (granted) {
        ScannerChrome(onClose = onClose, onScanned = onScanned)
    } else {
        CameraPermissionScreen(
            blocked = blocked,
            onAllow = { permissionLauncher.launch(Manifest.permission.CAMERA) },
            onOpenSettings = { context.openAppSettings() },
            onClose = onClose,
        )
    }
}

@Composable
private fun ScannerChrome(
    onClose: () -> Unit,
    onScanned: (RigatoolsCode) -> Unit,
) {
    var rejected by remember { mutableStateOf(false) }
    var torchOn by remember { mutableStateOf(false) }
    var camera by remember { mutableStateOf<Camera?>(null) }
    val lifecycleOwner = LocalLifecycleOwner.current
    val hasTorch = camera?.cameraInfo?.hasFlashUnit() == true

    LaunchedEffect(camera, lifecycleOwner) {
        val current = camera ?: run {
            torchOn = false
            return@LaunchedEffect
        }
        current.cameraInfo.torchState.observe(lifecycleOwner) { state ->
            torchOn = state == TorchState.ON
        }
    }

    fun accept(raw: String) {
        val code = QrPayload.parse(raw)
        if (code == null) {
            rejected = true
            return
        }
        onScanned(code)
    }

    Box(
        modifier = Modifier
            .fillMaxSize()
            .background(Color.Black),
    ) {
        CameraPreview(
            onCamera = { camera = it },
            onBarcode = ::accept,
            modifier = Modifier.fillMaxSize(),
        )

        ViewfinderOverlay(modifier = Modifier.fillMaxSize())

        Row(
            modifier = Modifier
                .align(Alignment.TopCenter)
                .fillMaxWidth()
                .background(Color.Black.copy(alpha = 0.35f))
                .statusBarsPadding()
                .padding(horizontal = 8.dp, vertical = 6.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            IconButton(
                onClick = onClose,
                modifier = Modifier.background(Color.Black.copy(alpha = 0.35f), CircleShape),
            ) {
                Icon(
                    painter = painterResource(R.drawable.ic_close),
                    contentDescription = stringResource(R.string.scanner_close),
                    tint = Color.White,
                )
            }
            Text(
                text = stringResource(R.string.scanner_title),
                style = MaterialTheme.typography.titleLarge,
                color = Color.White,
                modifier = Modifier
                    .weight(1f)
                    .padding(start = 12.dp),
            )
        }

        Column(
            modifier = Modifier
                .align(Alignment.BottomCenter)
                .fillMaxWidth()
                .navigationBarsPadding()
                .padding(horizontal = 20.dp, vertical = 20.dp),
            horizontalAlignment = Alignment.CenterHorizontally,
            verticalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            if (rejected) {
                Surface(
                    color = MaterialTheme.colorScheme.errorContainer,
                    contentColor = MaterialTheme.colorScheme.onErrorContainer,
                    shape = MaterialTheme.shapes.large,
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    Column(modifier = Modifier.padding(16.dp)) {
                        Text(
                            text = stringResource(R.string.scanner_reject_title),
                            style = MaterialTheme.typography.titleSmall,
                        )
                        Text(
                            text = stringResource(R.string.scanner_reject_body),
                            style = MaterialTheme.typography.bodyMedium,
                            modifier = Modifier.padding(top = 4.dp),
                        )
                    }
                }
            }

            if (hasTorch) {
                FilledTonalButton(
                    onClick = { camera?.cameraControl?.enableTorch(!torchOn) },
                    shape = MaterialTheme.shapes.extraLarge,
                    contentPadding = PaddingValues(horizontal = 20.dp),
                    modifier = Modifier.height(48.dp),
                ) {
                    Icon(
                        painter = painterResource(
                            if (torchOn) R.drawable.ic_flash_off else R.drawable.ic_flash_on,
                        ),
                        contentDescription = null,
                        modifier = Modifier.size(20.dp),
                    )
                    Spacer(Modifier.width(8.dp))
                    Text(
                        text = stringResource(
                            if (torchOn) R.string.scanner_torch_off else R.string.scanner_torch_on,
                        ),
                    )
                }
            }

            Text(
                text = stringResource(R.string.scanner_hint),
                style = MaterialTheme.typography.bodyMedium,
                color = Color.White.copy(alpha = 0.85f),
                textAlign = TextAlign.Center,
                modifier = Modifier
                    .fillMaxWidth()
                    .background(Color.Black.copy(alpha = 0.35f), MaterialTheme.shapes.medium)
                    .padding(horizontal = 16.dp, vertical = 10.dp),
            )
        }
    }
}

@Composable
private fun CameraPermissionScreen(
    blocked: Boolean,
    onAllow: () -> Unit,
    onOpenSettings: () -> Unit,
    onClose: () -> Unit,
) {
    Scaffold(
        modifier = Modifier.fillMaxSize(),
        containerColor = MaterialTheme.colorScheme.surface,
        topBar = {
            TopAppBar(
                title = { Text(stringResource(R.string.scanner_title)) },
                navigationIcon = {
                    IconButton(onClick = onClose) {
                        Icon(
                            painter = painterResource(R.drawable.ic_close),
                            contentDescription = stringResource(R.string.scanner_close),
                        )
                    }
                },
                colors = TopAppBarDefaults.topAppBarColors(containerColor = Color.Transparent),
            )
        },
    ) { padding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding)
                .padding(horizontal = 28.dp, vertical = 16.dp),
            verticalArrangement = Arrangement.Center,
            horizontalAlignment = Alignment.CenterHorizontally,
        ) {
            Image(
                painter = painterResource(R.drawable.ic_badge),
                contentDescription = null,
                modifier = Modifier.size(72.dp),
            )
            Text(
                text = stringResource(
                    if (blocked) {
                        R.string.scanner_permission_blocked_title
                    } else {
                        R.string.scanner_permission_title
                    },
                ),
                style = MaterialTheme.typography.headlineSmall,
                textAlign = TextAlign.Center,
                modifier = Modifier.padding(top = 20.dp),
            )
            Text(
                text = stringResource(
                    if (blocked) {
                        R.string.scanner_permission_blocked_body
                    } else {
                        R.string.scanner_permission_body
                    },
                ),
                style = MaterialTheme.typography.bodyMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                textAlign = TextAlign.Center,
                modifier = Modifier.padding(top = 8.dp),
            )
            Button(
                onClick = if (blocked) onOpenSettings else onAllow,
                shape = MaterialTheme.shapes.large,
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(top = 24.dp)
                    .height(56.dp),
            ) {
                Text(
                    text = stringResource(
                        if (blocked) R.string.action_open_settings else R.string.scanner_permission_allow,
                    ),
                    style = MaterialTheme.typography.titleMedium,
                )
            }
            TextButton(
                onClick = onClose,
                modifier = Modifier.padding(top = 8.dp),
            ) {
                Text(stringResource(R.string.scanner_manual))
            }
        }
    }
}

@Composable
private fun ViewfinderOverlay(modifier: Modifier = Modifier) {
    val animations = LocalAnimationsEnabled.current
    val accent = MaterialTheme.colorScheme.inversePrimary
    val progress = if (animations) {
        val transition = rememberInfiniteTransition(label = "scanLine")
        val value by transition.animateFloat(
            initialValue = 0.08f,
            targetValue = 0.92f,
            animationSpec = infiniteRepeatable(
                animation = tween(durationMillis = 2200, easing = LinearEasing),
                repeatMode = RepeatMode.Reverse,
            ),
            label = "scanLineProgress",
        )
        value
    } else {
        0.5f
    }

    Canvas(modifier = modifier) {
        val side = min(size.width * 0.78f, 300.dp.toPx())
        val left = (size.width - side) / 2f
        val top = (size.height - side) / 2f - 24.dp.toPx()
        val radius = 28.dp.toPx()
        val cutout = Rect(left, top, left + side, top + side)

        val scrim = Path().apply {
            fillType = PathFillType.EvenOdd
            addRect(Rect(0f, 0f, size.width, size.height))
            addRoundRect(
                androidx.compose.ui.geometry.RoundRect(
                    left,
                    top,
                    left + side,
                    top + side,
                    CornerRadius(radius),
                ),
            )
        }
        drawPath(scrim, Color.Black.copy(alpha = 0.55f))
        drawRoundRect(
            color = Color.White.copy(alpha = 0.3f),
            topLeft = Offset(left, top),
            size = Size(side, side),
            cornerRadius = CornerRadius(radius),
            style = Stroke(width = 1.5.dp.toPx()),
        )

        val arm = 34.dp.toPx()
        val stroke = 5.dp.toPx()
        val bracket = Color.White
        listOf(
            Offset(left, top) to Offset(1f, 0f),
            Offset(left, top) to Offset(0f, 1f),
            Offset(left + side, top) to Offset(-1f, 0f),
            Offset(left + side, top) to Offset(0f, 1f),
            Offset(left, top + side) to Offset(1f, 0f),
            Offset(left, top + side) to Offset(0f, -1f),
            Offset(left + side, top + side) to Offset(-1f, 0f),
            Offset(left + side, top + side) to Offset(0f, -1f),
        ).forEach { (start, direction) ->
            drawLine(
                color = bracket,
                start = start + Offset(direction.x * 4.dp.toPx(), direction.y * 4.dp.toPx()),
                end = start + Offset(direction.x * arm, direction.y * arm),
                strokeWidth = stroke,
                cap = StrokeCap.Round,
            )
        }

        if (animations) {
            val y = cutout.top + cutout.height * progress
            drawLine(
                brush = Brush.horizontalGradient(
                    colors = listOf(Color.Transparent, accent, Color.Transparent),
                    startX = cutout.left,
                    endX = cutout.right,
                ),
                start = Offset(cutout.left + 2.dp.toPx(), y),
                end = Offset(cutout.right - 2.dp.toPx(), y),
                strokeWidth = 3.dp.toPx(),
                cap = StrokeCap.Round,
            )
        }
    }
}

@Composable
private fun CameraPreview(
    onCamera: (Camera?) -> Unit,
    onBarcode: (String) -> Unit,
    modifier: Modifier = Modifier,
) {
    val context = LocalContext.current
    val lifecycleOwner = LocalLifecycleOwner.current
    val cameraCallback = rememberUpdatedState(onCamera)
    val barcodeCallback = rememberUpdatedState(onBarcode)
    val previewView = remember {
        PreviewView(context).apply {
            implementationMode = PreviewView.ImplementationMode.COMPATIBLE
            scaleType = PreviewView.ScaleType.FILL_CENTER
        }
    }
    val providerFuture = remember { ProcessCameraProvider.getInstance(context) }
    val analyzer = remember { QrAnalyzer { raw -> barcodeCallback.value(raw) } }

    DisposableEffect(lifecycleOwner) {
        val executor = ContextCompat.getMainExecutor(context)
        var provider: ProcessCameraProvider? = null

        fun bind() {
            val ready = provider ?: return
            val preview = Preview.Builder().build().apply {
                setSurfaceProvider(previewView.surfaceProvider)
            }
            val analysis = ImageAnalysis.Builder()
                .setBackpressureStrategy(ImageAnalysis.STRATEGY_KEEP_ONLY_LATEST)
                .build()
                .apply { setAnalyzer(executor, analyzer) }
            try {
                ready.unbindAll()
                val camera = ready.bindToLifecycle(
                    lifecycleOwner,
                    CameraSelector.DEFAULT_BACK_CAMERA,
                    preview,
                    analysis,
                )
                cameraCallback.value(camera)
            } catch (e: Exception) {
                cameraCallback.value(null)
            }
        }

        val binder = Runnable {
            provider = try {
                providerFuture.get()
            } catch (e: Exception) {
                null
            }
            bind()
        }
        providerFuture.addListener(binder, executor)

        val observer = LifecycleEventObserver { _, event ->
            when (event) {
                Lifecycle.Event.ON_STOP -> {
                    // Hand the camera back to the system while the app is not visible.
                    analyzer.active = false
                    provider?.unbindAll()
                    cameraCallback.value(null)
                }

                Lifecycle.Event.ON_START -> {
                    analyzer.active = true
                    if (provider != null) bind()
                }

                else -> Unit
            }
        }
        lifecycleOwner.lifecycle.addObserver(observer)

        onDispose {
            analyzer.active = false
            lifecycleOwner.lifecycle.removeObserver(observer)
            provider?.unbindAll()
            analyzer.close()
            cameraCallback.value(null)
        }
    }

    AndroidView(factory = { previewView }, modifier = modifier)
}

/** Runs ML Kit on the camera frames. Only QR codes are requested, and only the first good read is used. */
private class QrAnalyzer(private val onBarcode: (String) -> Unit) : ImageAnalysis.Analyzer {

    @Volatile
    var active: Boolean = true

    private val scanner = BarcodeScanning.getClient(
        BarcodeScannerOptions.Builder()
            .setBarcodeFormats(Barcode.FORMAT_QR_CODE)
            .build(),
    )

    @OptIn(ExperimentalGetImage::class)
    override fun analyze(image: ImageProxy) {
        val media = image.image
        if (!active || media == null) {
            image.close()
            return
        }
        val input = InputImage.fromMediaImage(media, image.imageInfo.rotationDegrees)
        scanner.process(input)
            .addOnSuccessListener { barcodes ->
                val value = barcodes.firstOrNull { it.format == Barcode.FORMAT_QR_CODE }?.rawValue
                if (value != null && active) onBarcode(value)
            }
            .addOnCompleteListener { image.close() }
    }

    fun close() {
        active = false
        scanner.close()
    }
}

private fun Context.hasCameraPermission(): Boolean =
    ContextCompat.checkSelfPermission(this, Manifest.permission.CAMERA) ==
        PackageManager.PERMISSION_GRANTED

private fun Context.findActivity(): Activity? {
    var current: Context = this
    while (current is ContextWrapper) {
        if (current is Activity) return current
        current = current.baseContext
    }
    return null
}

private fun Context.openAppSettings() {
    val intent = Intent(
        Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
        Uri.fromParts("package", packageName, null),
    ).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
    try {
        startActivity(intent)
    } catch (e: Exception) {
        // Nothing else to open; the token can still be typed by hand.
    }
}
