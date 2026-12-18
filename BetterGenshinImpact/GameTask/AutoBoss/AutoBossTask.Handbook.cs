using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace BetterGenshinImpact.GameTask.AutoBoss;

/// <summary>
/// 自动首领讨伐的冒险之证传送层：从「讨伐」页找到首领并「传送并追踪」，不依赖大地图图标识别；
/// 任何一步不符合预期都返回失败，由调用方回退到路线文件里的坐标传送。
/// </summary>
public partial class AutoBossTask
{
    /// <summary>冒险之证传送落点与路线文件传送点之间允许的最大距离（游戏坐标）。</summary>
    private const double HandbookLandingTolerance = 60;

    /// <summary>冒险之证传送整套流程最多尝试的次数，之后才回退到坐标路线。</summary>
    private const int HandbookTeleportAttempts = 2;

    /// <summary>讨伐列表里每个首领图标下方的等级标签，用它定位图标。</summary>
    private static readonly Regex HandbookLevelLabelRegex = new(@"^Lv\.?\s*\d+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>比较首领名称时忽略的空白和间隔号等符号。</summary>
    private static readonly Regex HandbookNameNoiseRegex = new(@"[\s·•・.\-—]", RegexOptions.Compiled);

    /// <summary>冒险之证页面上识别到的一段文字，坐标为 1080P 基准下的中心点。</summary>
    /// <param name="Text">识别到的文字。</param>
    /// <param name="X">中心点 X。</param>
    /// <param name="Y">中心点 Y。</param>
    private readonly record struct HandbookText(string Text, double X, double Y);

    /// <summary>
    /// 尝试经冒险之证传送到首领附近，并执行路线文件中传送点之后的步行段。
    /// </summary>
    /// <returns>已经走完前往路线返回 true；需要回退到完整坐标路线返回 false。</returns>
    private async Task<bool> TryNavigateByHandbook()
    {
        var fileName = $"{_taskParam.BossName}前往.json";
        var route = PathingTask.BuildFromFilePath(BuildPathingAssetPath(fileName)) ?? throw new Exception($"路径文件解析失败：{fileName}");
        // 只接管“先传送、再步行”的路线，步行段沿用路线文件。
        if (route.Positions.Count < 2 || route.Positions[0].Type != WaypointType.Teleport.Code)
        {
            return false;
        }

        string? failure;
        try
        {
            failure = await TeleportByHandbook(_taskParam.BossName);
            if (failure == null)
            {
                await _runtime.Delay(1000, _ct);
                failure = CheckHandbookLanding(route);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            failure = e.Message;
        }

        if (failure != null)
        {
            _logger.LogWarning("{Name}：冒险之证传送未成功（{Reason}），改用坐标路线", TaskName, failure);
            return false;
        }

        _logger.LogInformation("{Name}：已通过冒险之证传送到 {Boss} 附近", TaskName, _taskParam.BossName);
        var walkTask = new PathingTask
        {
            Info = route.Info,
            Config = route.Config,
            Positions = route.Positions.Skip(1).ToList()
        };
        await RunPathingTask(walkTask);
        return true;
    }

    /// <summary>
    /// 经冒险之证传送到首领附近；界面偶尔不响应点击，整套流程失败时重试一次。
    /// </summary>
    /// <param name="bossName">首领名称。</param>
    /// <returns>成功返回 null，失败返回最后一次的原因。</returns>
    private async Task<string?> TeleportByHandbook(string bossName)
    {
        string? failure = null;
        for (var attempt = 1; attempt <= HandbookTeleportAttempts; attempt++)
        {
            failure = await TeleportByHandbookOnce(bossName);
            if (failure == null)
            {
                return null;
            }

            if (attempt < HandbookTeleportAttempts)
            {
                _logger.LogInformation("{Name}：冒险之证传送第 {Attempt} 次未成功（{Reason}），重试", TaskName, attempt, failure);
            }
        }

        return failure;
    }

    /// <summary>
    /// 打开冒险之证「讨伐」页，筛选首领并选中目标，点击「前往」后在地图面板上「传送并追踪」。
    /// </summary>
    /// <param name="bossName">首领名称。</param>
    /// <returns>成功返回 null，失败返回原因。</returns>
    private async Task<string?> TeleportByHandbookOnce(string bossName)
    {
        await _returnMainUiTask.Start(_ct);
        await _runtime.Delay(500, _ct);
        InputHub.Foreground.SimulateAction(GIActions.OpenAdventurerHandbook);
        await _runtime.Delay(2000, _ct);

        // 左侧页签 → 讨伐
        if (!await ClickHandbookText("讨伐", 200, 180, 220, 640))
        {
            return "冒险之证里没有找到「讨伐」页签";
        }

        await _runtime.Delay(1000, _ct);

        // 分类下拉 → 首领
        _runtime.GameRegion1080PPosClick(555, 204);
        await _runtime.Delay(800, _ct);
        if (!await ClickHandbookText("首领", 390, 230, 340, 290))
        {
            return "讨伐页没有找到「首领」筛选";
        }

        await _runtime.Delay(1000, _ct);

        if (!await SelectHandbookBoss(bossName))
        {
            return $"讨伐列表里没有找到 {bossName}";
        }

        // 右页按钮：已在追踪时先点一次取消，再点「前往」打开地图面板；点击没有生效时重新读按钮再点。
        var panelOpened = false;
        var buttonText = string.Empty;
        for (var i = 0; i < 6 && !panelOpened; i++)
        {
            buttonText = string.Concat(ReadHandbookTexts(1300, 805, 300, 75).Select(t => t.Text));
            if (buttonText.Contains("停止追踪", StringComparison.Ordinal))
            {
                _runtime.GameRegion1080PPosClick(1442, 842);
                await _runtime.Delay(1500, _ct);
            }
            else if (buttonText.Contains("前往", StringComparison.Ordinal))
            {
                // 取消追踪后列表可能重排，点「前往」前再确认右页仍是目标首领。
                if (!IsHandbookBossSelected(bossName))
                {
                    return $"点击「前往」前右页已不是 {bossName}";
                }

                _runtime.GameRegion1080PPosClick(1442, 842);
                panelOpened = await WaitHandbookMapPanel(bossName, 8);
            }
            else
            {
                // 读不到按钮文字时，可能上一次点击已经打开了地图面板。
                panelOpened = await WaitHandbookMapPanel(bossName, 1);
            }
        }

        if (!panelOpened)
        {
            return $"没有打开 {bossName} 的地图面板（详情页按钮：{buttonText}）";
        }

        // 地图右侧面板底部按钮：传送到最近的锚点并追踪首领。
        var teleportButton = new HandbookText(string.Empty, 0, 0);
        var panelButtonText = string.Empty;
        for (var i = 0; i < 6 && teleportButton.Text.Length == 0; i++)
        {
            var texts = ReadHandbookTexts(1440, 970, 470, 75);
            panelButtonText = string.Concat(texts.Select(t => t.Text));
            foreach (var text in texts)
            {
                if (text.Text.Contains("传送", StringComparison.Ordinal))
                {
                    teleportButton = text;
                    break;
                }
            }

            if (teleportButton.Text.Length == 0)
            {
                await _runtime.Delay(500, _ct);
            }
        }

        if (teleportButton.Text.Length == 0)
        {
            return $"地图面板上没有「传送并追踪」（按钮：{panelButtonText}）";
        }

        _runtime.GameRegion1080PPosClick(teleportButton.X, teleportButton.Y);

        // 等待传送加载结束回到主界面。
        await _runtime.Delay(2500, _ct);
        for (var i = 0; i < 80; i++)
        {
            using (var capture = _runtime.CaptureToRectArea())
            {
                if (Bv.IsInMainUi(capture))
                {
                    return null;
                }
            }

            await _runtime.Delay(500, _ct);
        }

        return "传送后没有回到主界面";
    }

    /// <summary>
    /// 判断冒险之证右页标题是否为目标首领。
    /// </summary>
    /// <param name="bossName">首领名称。</param>
    /// <returns>右页显示的是目标首领时返回 true。</returns>
    private bool IsHandbookBossSelected(string bossName)
    {
        var title = NormalizeHandbookName(string.Concat(ReadHandbookTexts(1040, 250, 500, 60).Select(t => t.Text)));
        return title == NormalizeHandbookName(bossName);
    }

    /// <summary>
    /// 等待大地图右侧出现目标首领的信息面板（面板标题含首领名称）。
    /// </summary>
    /// <param name="bossName">首领名称。</param>
    /// <param name="retryTimes">最多识别次数，每次间隔 500 毫秒。</param>
    /// <returns>面板已出现返回 true。</returns>
    private async Task<bool> WaitHandbookMapPanel(string bossName, int retryTimes)
    {
        var targetName = NormalizeHandbookName(bossName);
        for (var i = 0; i < retryTimes; i++)
        {
            await _runtime.Delay(500, _ct);
            var header = NormalizeHandbookName(string.Concat(ReadHandbookTexts(1440, 5, 420, 65).Select(t => t.Text)));
            if (header.Contains(targetName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 在讨伐列表里逐个点选首领图标，用右页标题确认名称，找不到时向下滚动。
    /// </summary>
    /// <param name="bossName">首领名称。</param>
    /// <returns>右页已经显示目标首领时返回 true。</returns>
    private async Task<bool> SelectHandbookBoss(string bossName)
    {
        var targetName = NormalizeHandbookName(bossName);
        var seenTitles = new HashSet<string>();
        for (var pass = 0; pass < 25; pass++)
        {
            var labels = ReadHandbookTexts(395, 250, 575, 635)
                .Where(t => HandbookLevelLabelRegex.IsMatch(t.Text))
                .ToList();
            var freshCount = 0;
            foreach (var label in labels)
            {
                // 图标在等级标签正上方；被列表上沿裁掉的一行跳过。
                var iconY = label.Y - 65;
                if (iconY < 260)
                {
                    continue;
                }

                _runtime.GameRegion1080PPosClick(label.X, iconY);
                await _runtime.Delay(450, _ct);
                var title = NormalizeHandbookName(string.Concat(ReadHandbookTexts(1040, 250, 500, 60).Select(t => t.Text)));
                if (seenTitles.Add(title))
                {
                    freshCount++;
                }

                if (title == targetName)
                {
                    return true;
                }
            }

            // 滚动后没有出现新的首领，说明已经到底。
            if (pass > 0 && freshCount == 0)
            {
                return false;
            }

            _runtime.GameRegion1080PPosMove(680, 600);
            await _runtime.Delay(100, _ct);
            for (var i = 0; i < 6; i++)
            {
                InputHub.Foreground.Mouse.VerticalScroll(-1);
                await _runtime.Delay(60, _ct);
            }

            await _runtime.Delay(700, _ct);
        }

        return false;
    }

    /// <summary>
    /// 用小地图定位确认落点就在路线文件的传送点附近，避免从别的锚点出发走错路。
    /// </summary>
    /// <param name="route">首领前往路线。</param>
    /// <returns>落点符合预期返回 null，否则返回原因。</returns>
    private string? CheckHandbookLanding(PathingTask route)
    {
        var expected = route.Positions[0];
        var map = MapManager.GetMap(route.Info.MapName, route.Info.MapMatchMethod);
        Navigation.WarmUp(route.Info.MapMatchMethod);
        // 先在预期落点附近做局部匹配，失败时定位内部会退回全图匹配。
        var expectedImagePosition = map.ConvertGenshinMapCoordinatesToImageCoordinates(new Point2f((float)expected.X, (float)expected.Y));
        Navigation.SetPrevPosition(expectedImagePosition.X, expectedImagePosition.Y);

        using var capture = _runtime.CaptureToRectArea();
        var imagePosition = Navigation.GetPositionStable(capture, route.Info.MapName, route.Info.MapMatchMethod);
        if (imagePosition == default)
        {
            return "传送后没有识别到小地图位置";
        }

        var position = map.ConvertImageCoordinatesToGenshinMapCoordinates(imagePosition);
        if (position == null)
        {
            return "传送后没有识别到小地图位置";
        }

        var distance = Math.Sqrt(Math.Pow(position.Value.X - expected.X, 2) + Math.Pow(position.Value.Y - expected.Y, 2));
        return distance <= HandbookLandingTolerance
            ? null
            : $"落点 ({position.Value.X:F1}, {position.Value.Y:F1}) 距路线传送点 {distance:F0}";
    }

    /// <summary>
    /// 在 1080P 基准矩形内查找包含指定文字的区域并点击，界面还没刷新出来时重试。
    /// </summary>
    /// <param name="text">要点击的文字。</param>
    /// <param name="x">基准 X 坐标。</param>
    /// <param name="y">基准 Y 坐标。</param>
    /// <param name="width">基准宽度。</param>
    /// <param name="height">基准高度。</param>
    /// <param name="retryTimes">最多识别次数，每次间隔 500 毫秒。</param>
    /// <returns>点击成功返回 true。</returns>
    private async Task<bool> ClickHandbookText(string text, int x, int y, int width, int height, int retryTimes = 5)
    {
        for (var i = 0; i < retryTimes; i++)
        {
            foreach (var item in ReadHandbookTexts(x, y, width, height))
            {
                if (item.Text.Contains(text, StringComparison.Ordinal))
                {
                    _runtime.GameRegion1080PPosClick(item.X, item.Y);
                    return true;
                }
            }

            await _runtime.Delay(500, _ct);
        }

        return false;
    }

    /// <summary>
    /// 识别 1080P 基准矩形内的文字。
    /// </summary>
    /// <param name="x">基准 X 坐标。</param>
    /// <param name="y">基准 Y 坐标。</param>
    /// <param name="width">基准宽度。</param>
    /// <param name="height">基准高度。</param>
    /// <returns>识别结果，坐标已换算回 1080P 基准。</returns>
    private List<HandbookText> ReadHandbookTexts(int x, int y, int width, int height)
    {
        using var capture = _runtime.CaptureToRectArea();
        return capture.FindMulti(RecognitionObject.Ocr(ScaleRect(x, y, width, height)))
            .Select(r => new HandbookText(r.Text.Trim(), (r.X + r.Width / 2.0) / AssetScale, (r.Y + r.Height / 2.0) / AssetScale))
            .ToList();
    }

    /// <summary>
    /// 去掉首领名称里的空白和间隔号，降低 OCR 标点差异的影响。
    /// </summary>
    /// <param name="name">原始名称。</param>
    /// <returns>用于比较的名称。</returns>
    private static string NormalizeHandbookName(string name)
    {
        return HandbookNameNoiseRegex.Replace(name, string.Empty);
    }
}
