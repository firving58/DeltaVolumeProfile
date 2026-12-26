// DeltaVolumeProfile.cs — NinjaTrader 8 drawing tool
// A fixed-range volume profile drawn as a compact column: delta (buys at the ask minus sells at the bid) at each
// price on the left of the centre line, total volume on the right, with point of control and value area.
// Click once at the first bar and once at the last bar of the range. Drag the edges to change the range.
//
// Needs the DeltaProfileFeed indicator on the same chart (with Tick Replay on for history): drawing tools
// can't see individual trades, so the feed records them and this tool reads them.
//
// Install: copy to Documents\NinjaTrader 8\bin\Custom\DrawingTools\ and compile (F5) in the NinjaScript Editor.

#region Using declarations
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Xml.Serialization;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.Gui.Tools;
#endregion

namespace NinjaTrader.NinjaScript.DrawingTools
{
	public enum DeltaProfilePlacement
	{
		AtRangeStart,
		AtRangeEnd
	}

	[CLSCompliant(false)]
	public class DeltaVolumeProfile : DrawingTool
	{
		private const double cursorSensitivity = 15;
		private ChartAnchor editingAnchor;

		// Last drawn area, for the cursor and selection
		private SharpDX.RectangleF profileRect;
		private SharpDX.RectangleF rangeRect;
		private bool hasRects;

		// Handle on the centre line, below the profile, for resizing the delta side on the chart
		private SharpDX.RectangleF gripRect;
		private float lastColLeft;
		private bool resizingDelta;

		// Cached profile
		private class Level
		{
			public double Price;   // centre price of the row
			public long Buy;
			public long Sell;
			public long Volume { get { return Buy + Sell; } }
			public long Delta { get { return Buy - Sell; } }
		}
		private List<Level> levels = new List<Level>();   // ascending price
		private int pocIdx = -1, vaLoIdx = -1, vaHiIdx = -1;
		private long totalBuy, totalSell;
		private int cacheFrom = -1, cacheTo = -1, cacheVersion = -1, cacheTicks = -1, cacheVaPct = -1;
		private NinjaTrader.NinjaScript.Indicators.DeltaProfileFeed cacheFeed;
		private int barsWithData;
		private string message;

		public override IEnumerable<ChartAnchor> Anchors { get { return new[] { StartAnchor, EndAnchor }; } }

		[Display(Order = 1)]
		public ChartAnchor StartAnchor { get; set; }

		[Display(Order = 2)]
		public ChartAnchor EndAnchor { get; set; }

		#region Cursor, selection, mouse

		public override Cursor GetCursor(ChartControl chartControl, ChartPanel chartPanel, ChartScale chartScale, Point point)
		{
			switch (DrawingState)
			{
				case DrawingState.Building: return Cursors.Pen;
				case DrawingState.Editing: return IsLocked ? Cursors.No : Cursors.SizeWE;
				case DrawingState.Moving: return IsLocked ? Cursors.No : Cursors.SizeAll;
				default:
					if (IsSelected && !IsLocked && hasRects && NearGrip(point))
						return Cursors.SizeWE;
					ChartAnchor closest = GetClosestAnchor(chartControl, chartPanel, chartScale, cursorSensitivity, point);
					if (closest != null)
						return IsLocked ? Cursors.Arrow : Cursors.SizeWE;
					if (hasRects && (Contains(profileRect, point) || Contains(rangeRect, point)))
						return IsLocked ? Cursors.Arrow : Cursors.SizeAll;
					return null;
			}
		}

		private bool NearGrip(Point p)
		{
			return p.X >= gripRect.Left - 4 && p.X <= gripRect.Right + 4 && p.Y >= gripRect.Top - 4 && p.Y <= gripRect.Bottom + 4;
		}

		private static bool Contains(SharpDX.RectangleF r, Point p)
		{
			return p.X >= r.Left && p.X <= r.Right && p.Y >= r.Top && p.Y <= r.Bottom;
		}

		public override Point[] GetSelectionPoints(ChartControl chartControl, ChartScale chartScale)
		{
			ChartPanel chartPanel = chartControl.ChartPanels[PanelIndex];
			return new[] { StartAnchor.GetPoint(chartControl, chartPanel, chartScale), EndAnchor.GetPoint(chartControl, chartPanel, chartScale) };
		}

		public override bool IsVisibleOnChart(ChartControl chartControl, ChartScale chartScale, DateTime firstTimeOnChart, DateTime lastTimeOnChart)
		{
			if (DrawingState == DrawingState.Building)
				return true;
			DateTime a = StartAnchor.Time < EndAnchor.Time ? StartAnchor.Time : EndAnchor.Time;
			DateTime b = StartAnchor.Time < EndAnchor.Time ? EndAnchor.Time : StartAnchor.Time;
			// The profile column can sit just outside the range, so keep drawing while the range is near the screen
			return b >= firstTimeOnChart.AddHours(-12) && a <= lastTimeOnChart.AddHours(12);
		}

		public override void OnMouseDown(ChartControl chartControl, ChartPanel chartPanel, ChartScale chartScale, ChartAnchor dataPoint)
		{
			switch (DrawingState)
			{
				case DrawingState.Building:
					if (StartAnchor.IsEditing)
					{
						dataPoint.CopyDataValues(StartAnchor);
						StartAnchor.IsEditing = false;
						dataPoint.CopyDataValues(EndAnchor);
					}
					else if (EndAnchor.IsEditing)
					{
						dataPoint.Price = StartAnchor.Price;
						dataPoint.CopyDataValues(EndAnchor);
						EndAnchor.IsEditing = false;
					}
					if (!StartAnchor.IsEditing && !EndAnchor.IsEditing)
					{
						DrawingState = DrawingState.Normal;
						IsSelected = false;
					}
					break;
				case DrawingState.Normal:
					Point point = dataPoint.GetPoint(chartControl, chartPanel, chartScale);
					if (IsSelected && !IsLocked && hasRects && NearGrip(point))
					{
						resizingDelta = true;
						editingAnchor = null;
						DrawingState = DrawingState.Editing;
						break;
					}
					editingAnchor = GetClosestAnchor(chartControl, chartPanel, chartScale, cursorSensitivity, point);
					if (editingAnchor != null)
					{
						editingAnchor.IsEditing = true;
						DrawingState = DrawingState.Editing;
					}
					else
					{
						Cursor c = GetCursor(chartControl, chartPanel, chartScale, point);
						if (c == Cursors.SizeAll)
							DrawingState = DrawingState.Moving;
						else if (c == null)
							IsSelected = false;
					}
					break;
			}
		}

		public override void OnMouseMove(ChartControl chartControl, ChartPanel chartPanel, ChartScale chartScale, ChartAnchor dataPoint)
		{
			if (IsLocked && DrawingState != DrawingState.Building)
				return;
			if (DrawingState == DrawingState.Building && EndAnchor.IsEditing)
			{
				dataPoint.Price = StartAnchor.Price;
				dataPoint.CopyDataValues(EndAnchor);
			}
			else if (DrawingState == DrawingState.Editing && resizingDelta)
			{
				Point p = dataPoint.GetPoint(chartControl, chartPanel, chartScale);
				DeltaWidth = Math.Max(20, Math.Min(2000, (int)Math.Round(p.X - lastColLeft)));
			}
			else if (DrawingState == DrawingState.Editing && editingAnchor != null)
			{
				double keep = editingAnchor.Price;
				dataPoint.CopyDataValues(editingAnchor);
				editingAnchor.Price = keep;
			}
			else if (DrawingState == DrawingState.Moving)
				foreach (ChartAnchor anchor in Anchors)
					anchor.MoveAnchor(InitialMouseDownAnchor, dataPoint, chartControl, chartPanel, chartScale, this);
		}

		public override void OnMouseUp(ChartControl chartControl, ChartPanel chartPanel, ChartScale chartScale, ChartAnchor dataPoint)
		{
			if (DrawingState == DrawingState.Building)
				return;
			if (editingAnchor != null)
				editingAnchor.IsEditing = false;
			DrawingState = DrawingState.Normal;
			editingAnchor = null;
			resizingDelta = false;
		}

		#endregion

		protected override void OnStateChange()
		{
			if (State == State.SetDefaults)
			{
				Name = "Delta Volume Profile";
				Description = "Fixed-range profile: delta per price on the left, total volume on the right. Needs the DeltaProfileFeed indicator on the chart (Tick Replay on).";
				DrawingState = DrawingState.Building;
				StartAnchor = new ChartAnchor { DisplayName = "Start", IsEditing = true, DrawingTool = this, IsYPropertyVisible = false };
				EndAnchor = new ChartAnchor { DisplayName = "End", IsEditing = true, DrawingTool = this, IsYPropertyVisible = false };

				TicksPerLevel = 1;
				Placement = DeltaProfilePlacement.AtRangeStart;
				DeltaWidth = 220;
				VolumeWidth = 150;
				ShowValueArea = true;
				ValueAreaPercent = 70;
				ShowPoc = true;
				ExtendPoc = false;
				ShowNumbers = true;
				ShowTotals = true;
				ShowRange = true;
				FontSize = 10;
				ProfileOpacity = 65;
				RangeOpacity = 6;

				BuyBrush = Brushes.LimeGreen;
				SellBrush = Brushes.Red;
				VolumeBrush = Brushes.Silver;
				PocBrush = Brushes.Gold;
				TextBrush = Brushes.WhiteSmoke;
				RangeBrush = Brushes.DodgerBlue;
			}
		}

		#region Profile data

		private ChartBars GetChartBars()
		{
			if (AttachedTo == null)
				return null;
			ChartBars chartBars = AttachedTo.ChartObject as ChartBars;
			if (chartBars == null && AttachedTo.ChartObject is NinjaTrader.Gui.NinjaScript.IChartBars)
				chartBars = ((NinjaTrader.Gui.NinjaScript.IChartBars)AttachedTo.ChartObject).ChartBars;
			return chartBars;
		}

		private int BarIndexOf(ChartAnchor anchor, ChartControl chartControl, ChartBars chartBars)
		{
			int idx;
			if (chartControl.BarSpacingType != BarSpacingType.TimeBased && anchor.SlotIndex >= 0)
				idx = (int)Math.Round(anchor.SlotIndex);
			else
				idx = chartBars.GetBarIdxByTime(chartControl, anchor.Time);
			return Math.Max(0, Math.Min(chartBars.Count - 1, idx));
		}

		private void Rebuild(NinjaTrader.NinjaScript.Indicators.DeltaProfileFeed feed, int from, int to, double tick)
		{
			int version = feed.DataVersion;
			bool rangeIsLive = to >= feed.LastBarWithData - 1;
			if (feed == cacheFeed && from == cacheFrom && to == cacheTo && TicksPerLevel == cacheTicks && ValueAreaPercent == cacheVaPct
				&& (version == cacheVersion || !rangeIsLive))
				return;

			cacheFeed = feed; cacheFrom = from; cacheTo = to; cacheTicks = TicksPerLevel; cacheVersion = version; cacheVaPct = ValueAreaPercent;

			Dictionary<int, long[]> raw = new Dictionary<int, long[]>();
			barsWithData = feed.Collect(from, to, raw);

			// Group ticks into rows of TicksPerLevel
			int tpl = Math.Max(1, TicksPerLevel);
			SortedDictionary<int, long[]> rows = new SortedDictionary<int, long[]>();
			foreach (KeyValuePair<int, long[]> kv in raw)
			{
				int g = (int)Math.Floor(kv.Key / (double)tpl) * tpl;
				long[] v;
				if (!rows.TryGetValue(g, out v)) { v = new long[2]; rows[g] = v; }
				v[0] += kv.Value[0];
				v[1] += kv.Value[1];
			}

			levels = new List<Level>(rows.Count);
			totalBuy = 0; totalSell = 0;
			foreach (KeyValuePair<int, long[]> kv in rows)
			{
				levels.Add(new Level { Price = (kv.Key + (tpl - 1) / 2.0) * tick, Buy = kv.Value[0], Sell = kv.Value[1] });
				totalBuy += kv.Value[0];
				totalSell += kv.Value[1];
			}

			// Point of control and value area (grow from the POC towards the larger neighbour)
			pocIdx = -1; vaLoIdx = -1; vaHiIdx = -1;
			if (levels.Count == 0)
				return;
			long maxV = -1;
			for (int i = 0; i < levels.Count; i++)
				if (levels[i].Volume > maxV) { maxV = levels[i].Volume; pocIdx = i; }
			long total = totalBuy + totalSell;
			double target = total * ValueAreaPercent / 100.0;
			int lo = pocIdx, hi = pocIdx;
			long acc = levels[pocIdx].Volume;
			while (acc < target && (lo > 0 || hi < levels.Count - 1))
			{
				long up = hi < levels.Count - 1 ? levels[hi + 1].Volume : -1;
				long dn = lo > 0 ? levels[lo - 1].Volume : -1;
				if (up >= dn) { hi++; acc += up; }
				else { lo--; acc += dn; }
			}
			vaLoIdx = lo; vaHiIdx = hi;
		}

		#endregion

		public override void OnRender(ChartControl chartControl, ChartScale chartScale)
		{
			ChartPanel chartPanel = chartControl.ChartPanels[PanelIndex];
			ChartBars chartBars = GetChartBars();
			if (chartBars == null || chartBars.Bars == null || chartBars.Count == 0)
				return;

			double tick = chartBars.Bars.Instrument.MasterInstrument.TickSize;
			int a = BarIndexOf(StartAnchor, chartControl, chartBars);
			int b = BarIndexOf(EndAnchor, chartControl, chartBars);
			int from = Math.Min(a, b), to = Math.Max(a, b);

			NinjaTrader.NinjaScript.Indicators.DeltaProfileFeed feed = NinjaTrader.NinjaScript.Indicators.DeltaProfileFeed.FindFor(chartBars.Bars);
			message = null;
			if (feed == null)
			{
				message = "Add the DeltaProfileFeed indicator to this chart";
				levels = new List<Level>();
				cacheFeed = null;
			}
			else
			{
				Rebuild(feed, from, to, tick);
				if (levels.Count == 0)
					message = feed.TickReplayOn ? "No trades recorded in this range yet" : "No tick data here: turn on Tick Replay";
				else if (barsWithData < to - from + 1 && !feed.TickReplayOn)
					message = "Partial: Tick Replay is off";
			}

			// Horizontal geometry: a fixed-width column, not stretched across the range
			float xStart = chartControl.GetXByBarIndex(chartBars, from);
			float xEnd = chartControl.GetXByBarIndex(chartBars, to);
			float colLeft = Placement == DeltaProfilePlacement.AtRangeStart ? xStart : xEnd;
			float axisX = colLeft + DeltaWidth;
			float colRight = axisX + VolumeWidth;

			// Vertical geometry
			double hiPrice, loPrice;
			if (levels.Count > 0)
			{
				double half = Math.Max(1, TicksPerLevel) * tick / 2.0;
				hiPrice = levels[levels.Count - 1].Price + half;
				loPrice = levels[0].Price - half;
			}
			else
			{
				hiPrice = loPrice = double.NaN;
				for (int i = from; i <= to; i++)
				{
					double h = chartBars.Bars.GetHigh(i), l = chartBars.Bars.GetLow(i);
					if (double.IsNaN(hiPrice) || h > hiPrice) hiPrice = h;
					if (double.IsNaN(loPrice) || l < loPrice) loPrice = l;
				}
			}
			float yTop = chartScale.GetYByValue(hiPrice);
			float yBot = chartScale.GetYByValue(loPrice);
			if (yBot - yTop < 4) { yTop -= 2; yBot += 2; }

			profileRect = new SharpDX.RectangleF(colLeft, yTop, colRight - colLeft, yBot - yTop);
			rangeRect = new SharpDX.RectangleF(Math.Min(xStart, xEnd), yTop, Math.Abs(xEnd - xStart), yBot - yTop);
			lastColLeft = colLeft;
			gripRect = new SharpDX.RectangleF(axisX - 5f, yBot + 4f, 10f, 10f);
			hasRects = true;

			// Keep the anchors (and their selection handles) level with the middle of the profile
			if (DrawingState == DrawingState.Normal || DrawingState == DrawingState.Moving)
			{
				Point mid = new Point(0, (yTop + yBot) / 2.0);
				StartAnchor.UpdateYFromDevicePoint(mid, chartScale);
				EndAnchor.UpdateYFromDevicePoint(mid, chartScale);
			}

			if (IsInHitTest)
			{
				// What is filled here is what can be clicked to select the tool
				RenderTarget.FillRectangle(profileRect, chartControl.SelectionBrush);
				RenderTarget.DrawRectangle(rangeRect, chartControl.SelectionBrush, 2f);
				if (IsSelected)
					RenderTarget.FillRectangle(gripRect, chartControl.SelectionBrush);
				return;
			}

			RenderTarget.AntialiasMode = SharpDX.Direct2D1.AntialiasMode.Aliased;
			SharpDX.Direct2D1.Brush buyDx = BuyBrush.ToDxBrush(RenderTarget);
			SharpDX.Direct2D1.Brush sellDx = SellBrush.ToDxBrush(RenderTarget);
			SharpDX.Direct2D1.Brush volDx = VolumeBrush.ToDxBrush(RenderTarget);
			SharpDX.Direct2D1.Brush pocDx = PocBrush.ToDxBrush(RenderTarget);
			SharpDX.Direct2D1.Brush textDx = TextBrush.ToDxBrush(RenderTarget);
			SharpDX.Direct2D1.Brush rangeDx = RangeBrush.ToDxBrush(RenderTarget);
			SharpDX.DirectWrite.TextFormat tfRight = new SimpleFont("Arial", FontSize).ToDirectWriteTextFormat();
			SharpDX.DirectWrite.TextFormat tfLeft = new SimpleFont("Arial", FontSize).ToDirectWriteTextFormat();
			tfRight.TextAlignment = SharpDX.DirectWrite.TextAlignment.Trailing;
			tfRight.ParagraphAlignment = SharpDX.DirectWrite.ParagraphAlignment.Center;
			tfRight.WordWrapping = SharpDX.DirectWrite.WordWrapping.NoWrap;
			tfLeft.TextAlignment = SharpDX.DirectWrite.TextAlignment.Leading;
			tfLeft.ParagraphAlignment = SharpDX.DirectWrite.ParagraphAlignment.Center;
			tfLeft.WordWrapping = SharpDX.DirectWrite.WordWrapping.NoWrap;

			try
			{
				float op = ProfileOpacity / 100f;

				// Selected range, lightly shaded
				if (ShowRange || IsSelected)
				{
					rangeDx.Opacity = RangeOpacity / 100f;
					RenderTarget.FillRectangle(rangeRect, rangeDx);
					if (IsSelected)
					{
						rangeDx.Opacity = 0.8f;
						RenderTarget.DrawRectangle(rangeRect, rangeDx, 1f);
					}
				}

				if (levels.Count > 0)
				{
					long maxVol = 1, maxAbsDelta = 1;
					foreach (Level lv in levels)
					{
						if (lv.Volume > maxVol) maxVol = lv.Volume;
						if (Math.Abs(lv.Delta) > maxAbsDelta) maxAbsDelta = Math.Abs(lv.Delta);
					}

					double halfRow = Math.Max(1, TicksPerLevel) * tick / 2.0;
					float rowH = Math.Abs(chartScale.GetYByValue(levels[0].Price - halfRow) - chartScale.GetYByValue(levels[0].Price + halfRow));
					float gap = rowH > 4 ? 1f : 0f;
					bool numbersFit = ShowNumbers && rowH >= FontSize + 2;

					for (int i = 0; i < levels.Count; i++)
					{
						Level lv = levels[i];
						float y0 = chartScale.GetYByValue(lv.Price + halfRow);
						float y1 = chartScale.GetYByValue(lv.Price - halfRow);
						float h = Math.Max(1f, y1 - y0 - gap);
						if (y1 < chartPanel.Y || y0 > chartPanel.Y + chartPanel.H)
							continue;

						// Delta, left of the centre line
						long d = lv.Delta;
						if (d != 0)
						{
							float w = (float)(DeltaWidth * Math.Abs(d) / (double)maxAbsDelta);
							SharpDX.Direct2D1.Brush db = d > 0 ? buyDx : sellDx;
							db.Opacity = op;
							RenderTarget.FillRectangle(new SharpDX.RectangleF(axisX - w, y0, Math.Max(1f, w), h), db);
						}

						// Volume, right of the centre line; brighter inside the value area
						bool inVa = ShowValueArea && i >= vaLoIdx && i <= vaHiIdx;
						bool isPoc = ShowPoc && i == pocIdx;
						float vw = (float)(VolumeWidth * lv.Volume / (double)maxVol);
						SharpDX.Direct2D1.Brush vb = isPoc ? pocDx : volDx;
						vb.Opacity = isPoc ? op : (ShowValueArea ? (inVa ? op : op * 0.45f) : op);
						RenderTarget.FillRectangle(new SharpDX.RectangleF(axisX + 1f, y0, Math.Max(1f, vw), h), vb);

						if (numbersFit)
						{
							textDx.Opacity = 1f;
							if (d != 0)
								RenderTarget.DrawText((d > 0 ? "+" : "") + Compact(d), tfRight, new SharpDX.RectangleF(colLeft, y0, DeltaWidth - 3f, h), textDx);
							RenderTarget.DrawText(Compact(lv.Volume), tfLeft, new SharpDX.RectangleF(axisX + 3f, y0, VolumeWidth, h), textDx);
						}
					}

					// Centre line
					textDx.Opacity = 0.5f;
					RenderTarget.DrawLine(new SharpDX.Vector2(axisX, yTop), new SharpDX.Vector2(axisX, yBot), textDx, 1f);

					// POC line (optionally to the right edge of the chart)
					if (ShowPoc && pocIdx >= 0)
					{
						float py = chartScale.GetYByValue(levels[pocIdx].Price);
						float px1 = ExtendPoc ? chartPanel.X + chartPanel.W : colRight;
						pocDx.Opacity = 1f;
						RenderTarget.DrawLine(new SharpDX.Vector2(colLeft, py), new SharpDX.Vector2(px1, py), pocDx, 1f);
					}

					// Value area edges
					if (ShowValueArea && vaLoIdx >= 0)
					{
						float vah = chartScale.GetYByValue(levels[vaHiIdx].Price + halfRow);
						float val = chartScale.GetYByValue(levels[vaLoIdx].Price - halfRow);
						volDx.Opacity = 0.7f;
						RenderTarget.DrawLine(new SharpDX.Vector2(axisX, vah), new SharpDX.Vector2(colRight, vah), volDx, 1f);
						RenderTarget.DrawLine(new SharpDX.Vector2(axisX, val), new SharpDX.Vector2(colRight, val), volDx, 1f);
					}

					// Totals above the column
					if (ShowTotals)
					{
						long td = totalBuy - totalSell;
						string s = "Δ " + (td > 0 ? "+" : "") + Compact(td) + "   Vol " + Compact(totalBuy + totalSell);
						SharpDX.Direct2D1.Brush tb = td >= 0 ? buyDx : sellDx;
						tb.Opacity = 1f;
						RenderTarget.DrawText(s, tfLeft, new SharpDX.RectangleF(colLeft, yTop - FontSize - 8f, colRight - colLeft + 200f, FontSize + 6f), tb);
					}
				}

				// Resize handle for the delta side
				if (IsSelected && !IsLocked)
				{
					textDx.Opacity = 1f;
					rangeDx.Opacity = 1f;
					RenderTarget.FillRectangle(gripRect, rangeDx);
					RenderTarget.DrawRectangle(gripRect, textDx, 1f);
					RenderTarget.DrawLine(new SharpDX.Vector2(axisX, yBot), new SharpDX.Vector2(axisX, gripRect.Top), textDx, 1f);
				}

				if (message != null)
				{
					textDx.Opacity = 1f;
					RenderTarget.DrawText(message, tfLeft, new SharpDX.RectangleF(colLeft, yBot + 16f, 400f, FontSize + 6f), textDx);
				}
			}
			finally
			{
				buyDx.Dispose(); sellDx.Dispose(); volDx.Dispose(); pocDx.Dispose(); textDx.Dispose(); rangeDx.Dispose();
				tfRight.Dispose(); tfLeft.Dispose();
			}
		}

		private static string Compact(long v)
		{
			long a = Math.Abs(v);
			if (a >= 1000000) return (v / 1000000.0).ToString("0.#") + "M";
			if (a >= 10000) return (v / 1000.0).ToString("0.#") + "k";
			return v.ToString();
		}

		#region Properties

		[Range(1, 100)]
		[Display(Name = "Ticks per row", Order = 1, GroupName = "Profile", Description = "1 = one row per tick.")]
		public int TicksPerLevel { get; set; }

		[Display(Name = "Place column at", Order = 2, GroupName = "Profile", Description = "Where the compact column sits: starting at the first bar of the range, or just after the last one.")]
		public DeltaProfilePlacement Placement { get; set; }

		[Range(10, 2000)]
		[Display(Name = "Delta side width (px)", Order = 3, GroupName = "Profile", Description = "Also adjustable on the chart: select the profile and drag the small handle under its centre line.")]
		public int DeltaWidth { get; set; }

		[Range(10, 2000)]
		[Display(Name = "Volume side width (px)", Order = 4, GroupName = "Profile")]
		public int VolumeWidth { get; set; }

		[Display(Name = "Show value area", Order = 5, GroupName = "Profile")]
		public bool ShowValueArea { get; set; }

		[Range(10, 100)]
		[Display(Name = "Value area (%)", Order = 6, GroupName = "Profile")]
		public int ValueAreaPercent { get; set; }

		[Display(Name = "Show POC", Order = 7, GroupName = "Profile")]
		public bool ShowPoc { get; set; }

		[Display(Name = "Extend POC to chart edge", Order = 8, GroupName = "Profile")]
		public bool ExtendPoc { get; set; }

		[Display(Name = "Show numbers (when rows are tall enough)", Order = 9, GroupName = "Profile")]
		public bool ShowNumbers { get; set; }

		[Display(Name = "Show total delta and volume", Order = 10, GroupName = "Profile")]
		public bool ShowTotals { get; set; }

		[Display(Name = "Shade the selected range", Order = 11, GroupName = "Profile")]
		public bool ShowRange { get; set; }

		[Range(6, 30)]
		[Display(Name = "Font size", Order = 12, GroupName = "Profile")]
		public int FontSize { get; set; }

		[Range(10, 100)]
		[Display(Name = "Profile opacity (%)", Order = 13, GroupName = "Profile")]
		public int ProfileOpacity { get; set; }

		[Range(0, 100)]
		[Display(Name = "Range shading opacity (%)", Order = 14, GroupName = "Profile")]
		public int RangeOpacity { get; set; }

		[XmlIgnore]
		[Display(Name = "Positive delta", Order = 1, GroupName = "Colors")]
		public Brush BuyBrush { get; set; }
		[Browsable(false)]
		public string BuyBrushSerialize { get { return Serialize.BrushToString(BuyBrush); } set { BuyBrush = Serialize.StringToBrush(value); } }

		[XmlIgnore]
		[Display(Name = "Negative delta", Order = 2, GroupName = "Colors")]
		public Brush SellBrush { get; set; }
		[Browsable(false)]
		public string SellBrushSerialize { get { return Serialize.BrushToString(SellBrush); } set { SellBrush = Serialize.StringToBrush(value); } }

		[XmlIgnore]
		[Display(Name = "Volume", Order = 3, GroupName = "Colors")]
		public Brush VolumeBrush { get; set; }
		[Browsable(false)]
		public string VolumeBrushSerialize { get { return Serialize.BrushToString(VolumeBrush); } set { VolumeBrush = Serialize.StringToBrush(value); } }

		[XmlIgnore]
		[Display(Name = "POC", Order = 4, GroupName = "Colors")]
		public Brush PocBrush { get; set; }
		[Browsable(false)]
		public string PocBrushSerialize { get { return Serialize.BrushToString(PocBrush); } set { PocBrush = Serialize.StringToBrush(value); } }

		[XmlIgnore]
		[Display(Name = "Text", Order = 5, GroupName = "Colors")]
		public Brush TextBrush { get; set; }
		[Browsable(false)]
		public string TextBrushSerialize { get { return Serialize.BrushToString(TextBrush); } set { TextBrush = Serialize.StringToBrush(value); } }

		[XmlIgnore]
		[Display(Name = "Range shading", Order = 6, GroupName = "Colors")]
		public Brush RangeBrush { get; set; }
		[Browsable(false)]
		public string RangeBrushSerialize { get { return Serialize.BrushToString(RangeBrush); } set { RangeBrush = Serialize.StringToBrush(value); } }

		#endregion
	}
}
