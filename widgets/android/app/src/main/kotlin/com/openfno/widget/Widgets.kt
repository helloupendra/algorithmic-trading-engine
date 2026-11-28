package com.openfno.widget

import android.app.PendingIntent
import android.appwidget.AppWidgetManager
import android.appwidget.AppWidgetProvider
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.DashPathEffect
import android.graphics.Paint
import android.graphics.Path
import android.os.Build
import android.os.Bundle
import android.util.TypedValue
import android.view.View
import android.widget.RemoteViews
import java.time.Instant
import kotlin.math.roundToInt

/** The 4×1 strip: three tinted tiles beside the mark. */
class StripWidget : PriceWidget()

/** The 2×2 square: a row per index, and a row for GIFT Nifty in the evening. */
class SquareWidget : PriceWidget()

abstract class PriceWidget : AppWidgetProvider() {
    override fun onEnabled(context: Context) = Refresh.now(context)

    override fun onUpdate(context: Context, manager: AppWidgetManager, ids: IntArray) {
        Widgets.draw(context)
        Refresh.ensure(context)
    }

    /** Resized: a taller strip or a wider square has room for the lines. */
    override fun onAppWidgetOptionsChanged(context: Context, manager: AppWidgetManager, id: Int, options: Bundle) =
        Widgets.draw(context)

    override fun onDisabled(context: Context) {
        if (!Widgets.anyPlaced(context)) Refresh.stop(context)
    }
}

/**
 * Draws every placed widget from the stored answer. The launcher may reuse the views it already
 * has, so each draw sets every value and visibility rather than trusting the layout's defaults.
 */
object Widgets {
    /** Longer chips give way to "Holiday" (WidgetView.label). */
    private const val LABEL_CHARS = 10

    /** What a widget showing a debug build's sample answer says where the chip would be. */
    private const val SAMPLE = "Sample"

    /** The mockups have no lines at 4×1 and 2×2; a strip resized to two rows or a square to three columns gets them. */
    private const val STRIP_LINES_MIN_HEIGHT = 150
    private const val SQUARE_LINES_MIN_WIDTH = 240

    private class Slot(val box: Int, val name: Int, val price: Int, val week: Int, val move: Int, val line: Int)

    private val tiles = listOf(
        Slot(R.id.t1, R.id.t1_name, R.id.t1_price, R.id.t1_week, R.id.t1_move, R.id.t1_line),
        Slot(R.id.t2, R.id.t2_name, R.id.t2_price, R.id.t2_week, R.id.t2_move, R.id.t2_line),
        Slot(R.id.t3, R.id.t3_name, R.id.t3_price, R.id.t3_week, R.id.t3_move, R.id.t3_line),
    )
    private val rows = listOf(
        Slot(R.id.r1, R.id.r1_name, R.id.r1_price, R.id.r1_week, R.id.r1_move, R.id.r1_line),
        Slot(R.id.r2, R.id.r2_name, R.id.r2_price, R.id.r2_week, R.id.r2_move, R.id.r2_line),
        Slot(R.id.r3, R.id.r3_name, R.id.r3_price, R.id.r3_week, R.id.r3_move, R.id.r3_line),
    )

    private class Content(val view: WidgetView?, val message: Int)

    private class SizeDp(val width: Int, val height: Int)

    fun anyPlaced(context: Context) =
        placed(context, StripWidget::class.java).isNotEmpty() || placed(context, SquareWidget::class.java).isNotEmpty()

    fun draw(context: Context, now: Instant = Instant.now()) {
        val manager = AppWidgetManager.getInstance(context)
        val content = content(Store(context), now)
        for (id in placed(context, StripWidget::class.java)) {
            manager.updateAppWidget(id, strip(context, content, size(manager, id)))
        }
        for (id in placed(context, SquareWidget::class.java)) {
            manager.updateAppWidget(id, square(context, content, size(manager, id)))
        }
    }

    private fun content(store: Store, now: Instant): Content {
        val last = store.last()
        return when {
            !store.hasSource -> Content(null, R.string.need_key)
            // A sample answer (debug builds) must never pass for the market: no live dot, and
            // the word "Sample" where the chip would be.
            last != null && store.mock != null ->
                Content(WidgetView.of(last.quotes, last.fetchedAt, now).copy(live = false, label = SAMPLE, holiday = false), 0)
            last != null -> Content(WidgetView.of(last.quotes, last.fetchedAt, now), 0)
            store.failure == Failure.REJECTED -> Content(null, R.string.key_rejected)
            store.failure != null -> Content(null, R.string.unreachable)
            else -> Content(null, R.string.loading)
        }
    }

    private fun strip(context: Context, content: Content, size: SizeDp): RemoteViews {
        val views = RemoteViews(context.packageName, R.layout.widget_strip)
        views.setOnClickPendingIntent(android.R.id.background, tap(context))
        val view = content.view
        views.message(context, content)
        if (view == null) {
            views.side(context, dot = false, label = null, move = null)
            tiles.forEach { views.show(it.box, false) }
            return views
        }
        val gift = view.gift
        when {
            view.live -> views.side(context, dot = true, label = context.getString(R.string.live), move = null)
            gift != null -> views.side(context, dot = gift.dot, label = context.getString(R.string.gift), move = gift.move)
            else -> views.side(context, dot = false, label = view.label(LABEL_CHARS), move = null)
        }
        // Each tile's share of the strip, less the strip's padding, the side column and the gaps.
        val tileWidth = (size.width - 16 - 56 - 18) / 3f - 18
        val lineHeight = size.height - 16 - 12 - 56f
        val lines = size.height >= STRIP_LINES_MIN_HEIGHT
        tiles.forEachIndexed { i, slot ->
            val row = view.rows.getOrNull(i)
            views.show(slot.box, row != null)
            if (row != null) {
                views.setInt(slot.box, "setBackgroundResource", row.move.tone.wash)
                views.fill(context, slot, row, if (lines) row.line else null, tileWidth, lineHeight)
            }
        }
        views.setContentDescription(android.R.id.background, describe(view))
        return views
    }

    private fun square(context: Context, content: Content, size: SizeDp): RemoteViews {
        val views = RemoteViews(context.packageName, R.layout.widget_square)
        views.setOnClickPendingIntent(android.R.id.background, tap(context))
        val view = content.view
        views.message(context, content)
        views.show(R.id.head_dot, view?.live == true)
        val chip = if (view == null || view.live) null else view.label(LABEL_CHARS)
        views.show(R.id.chip, chip != null)
        views.setTextViewText(R.id.chip, chip)

        val gift = view?.gift
        views.show(R.id.gift, gift != null)
        if (gift != null) {
            views.show(R.id.gift_dot, gift.dot)
            views.setTextViewText(R.id.gift_name, gift.name)
            views.setTextViewText(R.id.gift_price, gift.price)
            views.setTextViewText(R.id.gift_move, gift.move.text)
            views.textColor(context, R.id.gift_move, gift.move.tone.color)
        }
        // A fourth row (GIFT Nifty) has to share the height: the mockup steps the type down for it.
        val nameSize = if (gift != null) 9.5f else 10f
        val priceSize = if (gift != null) 15f else 16f
        val lineWidth = size.width - 32 - 80 - 56 - 16f
        val lines = size.width >= SQUARE_LINES_MIN_WIDTH
        rows.forEachIndexed { i, slot ->
            val row = view?.rows?.getOrNull(i)
            views.show(slot.box, row != null)
            if (row != null) {
                views.setTextViewTextSize(slot.name, TypedValue.COMPLEX_UNIT_SP, nameSize)
                views.setTextViewTextSize(slot.price, TypedValue.COMPLEX_UNIT_SP, priceSize)
                views.fill(context, slot, row, if (lines) row.line else null, lineWidth, 22f)
            }
        }
        if (view != null) views.setContentDescription(android.R.id.background, describe(view))
        return views
    }

    private fun RemoteViews.fill(
        context: Context, slot: Slot, row: IndexRow, line: Line?, widthDp: Float, heightDp: Float,
    ) {
        setTextViewText(slot.name, row.name)
        setTextViewText(slot.price, row.price)
        setTextViewText(slot.move, row.move.text)
        textColor(context, slot.move, row.move.tone.color)
        show(slot.week, row.week)
        val drawable = line != null && widthDp >= 24 && heightDp >= 12
        show(slot.line, drawable)
        if (line != null && drawable) {
            setImageViewBitmap(slot.line, lineBitmap(line, widthDp, heightDp, context.resources.displayMetrics.density))
            imageTint(context, slot.line, row.move.tone.color)
        }
    }

    private fun RemoteViews.side(context: Context, dot: Boolean, label: String?, move: Move?) {
        show(R.id.side_dot, dot)
        show(R.id.side_label, label != null)
        setTextViewText(R.id.side_label, label)
        show(R.id.side_move, move != null)
        if (move != null) {
            setTextViewText(R.id.side_move, move.text)
            textColor(context, R.id.side_move, move.tone.color)
        }
    }

    private fun RemoteViews.message(context: Context, content: Content) {
        show(R.id.message, content.view == null)
        if (content.view == null) setTextViewText(R.id.message, context.getText(content.message))
    }

    private fun RemoteViews.show(id: Int, visible: Boolean) =
        setViewVisibility(id, if (visible) View.VISIBLE else View.GONE)

    /** From Android 12 the colour resolves when the launcher applies the views, so it follows a theme switch at once. */
    private fun RemoteViews.textColor(context: Context, id: Int, color: Int) {
        if (Build.VERSION.SDK_INT >= 31) setColorStateList(id, "setTextColor", color)
        else setTextColor(id, context.getColor(color))
    }

    private fun RemoteViews.imageTint(context: Context, id: Int, color: Int) {
        if (Build.VERSION.SDK_INT >= 31) setColorStateList(id, "setImageTintList", color)
        else setInt(id, "setColorFilter", context.getColor(color))
    }

    private val Tone.color
        get() = when (this) {
            Tone.UP -> R.color.up
            Tone.DOWN -> R.color.down
            Tone.FLAT -> R.color.ink_2
        }

    private val Tone.wash
        get() = when (this) {
            Tone.UP -> R.drawable.tile_up
            Tone.DOWN -> R.drawable.tile_down
            Tone.FLAT -> R.drawable.tile_flat
        }

    /** Drawn in white; the ImageView's tint gives it the up or down colour. */
    private fun lineBitmap(line: Line, widthDp: Float, heightDp: Float, density: Float): Bitmap {
        val width = (widthDp * density).roundToInt()
        val height = (heightDp * density).roundToInt()
        val bitmap = Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888)
        val canvas = Canvas(bitmap)
        val plot = line.plot(width.toFloat(), height.toFloat(), inset = 2 * density)
        val path = Path().apply {
            moveTo(plot.xs[0], plot.ys[0])
            for (i in 1 until plot.xs.size) lineTo(plot.xs[i], plot.ys[i])
        }
        val area = Path(path).apply {
            lineTo(plot.xs.last(), plot.baseY)
            lineTo(plot.xs.first(), plot.baseY)
            close()
        }
        val paint = Paint(Paint.ANTI_ALIAS_FLAG).apply { color = Color.WHITE }

        paint.style = Paint.Style.FILL
        paint.alpha = 26
        canvas.drawPath(area, paint)

        paint.style = Paint.Style.STROKE
        paint.strokeWidth = density
        paint.alpha = 110
        paint.pathEffect = DashPathEffect(floatArrayOf(2 * density, 3 * density), 0f)
        canvas.drawLine(0f, plot.baseY, width.toFloat(), plot.baseY, paint)

        paint.pathEffect = null
        paint.alpha = 255
        paint.strokeWidth = 1.5f * density
        paint.strokeJoin = Paint.Join.ROUND
        paint.strokeCap = Paint.Cap.ROUND
        canvas.drawPath(path, paint)

        if (line.dots) {
            paint.style = Paint.Style.FILL
            plot.xs.indices.forEach { canvas.drawCircle(plot.xs[it], plot.ys[it], 1.7f * density, paint) }
        }
        return bitmap
    }

    private fun describe(view: WidgetView) =
        view.rows.joinToString(". ") { "${it.name} ${it.price}, ${it.move.text}" }

    private fun tap(context: Context): PendingIntent = PendingIntent.getActivity(
        context, 0,
        Intent(context, TapActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK),
        PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
    )

    private fun placed(context: Context, provider: Class<out PriceWidget>): IntArray =
        AppWidgetManager.getInstance(context).getAppWidgetIds(ComponentName(context, provider))

    /** In portrait a widget is as narrow as its minimum width and as tall as its maximum height. */
    private fun size(manager: AppWidgetManager, id: Int): SizeDp {
        val options = manager.getAppWidgetOptions(id)
        return SizeDp(
            options.getInt(AppWidgetManager.OPTION_APPWIDGET_MIN_WIDTH),
            options.getInt(AppWidgetManager.OPTION_APPWIDGET_MAX_HEIGHT),
        )
    }
}
