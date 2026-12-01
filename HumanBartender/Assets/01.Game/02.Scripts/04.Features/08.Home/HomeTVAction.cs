using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using HumanBartender.CutsceneStudio;
using UnityEngine;
using VContainer;

/// <summary>
/// TV 전원과 방송 컷씬을 처리한다. 선택지 로딩·표시는 공통 상호작용, 주변 방송은 Ambient 대상이 맡는다.
/// 그날 방송은 TV가 활성화될 때와 날짜가 바뀔 때 미리 준비해 두고, 메뉴는 그 결과로 바로 연다.
/// </summary>
[DisallowMultipleComponent]
public sealed class HomeTVAction : MonoBehaviour, IWorldInteractionAction
{
    [Header("TV 전원")]
    [SerializeField, Tooltip("TV 아래 IntractObjects_TV_on. 전원이 켜질 때만 활성화합니다.")]
    private GameObject powerVisual;
    [SerializeField, Tooltip("TV의 주변 방송 대상. 전원이 꺼지면 대사도 중단합니다.")]
    private WorldInteractionTarget ambientBroadcast;
    [Header("CSV · Studio 연결")]
    [SerializeField, Tooltip("본다·끈다·취소 선택지가 들어 있는 CSV 씬 ID입니다.")]
    private string menuSceneId = "home_tv_menu";
    [SerializeField, Tooltip("뒤에 현재 일차를 붙인 ID로 Studio Catalog를 조회합니다. 예: tv_news_d0")]
    private string programmeIdPrefix = "tv_news_d";
    [Inject] private IConditionUtil conditions;
    [Inject] private WorldAmbientDialogueController ambient;
    private CancellationTokenSource execution;
    private int currentDay;
    private ProgrammePreparation programme;
    /// <summary>방송을 준비하는 함수. 테스트가 Addressables 대신 바꿔 넣는다.</summary>
    internal Func<string, CancellationToken, UniTask<StudioPlaybackService.PreparedSequence>> PrepareProgramme =
        (id, token) => StudioPlaybackService.PrepareAsync(id, token);
    public bool IsPoweredOn { get; private set; }
    public bool CanExecute => isActiveAndEnabled && execution == null && powerVisual != null &&
        ambientBroadcast != null && conditions != null;

    private void OnEnable()
    {
        currentDay = GameStateManager.Instance.CurrentDay;
        SetPower(false);
        // 끝나지 않은 상호작용이 남아 있으면 그 finally의 SynchronizeDay가 맞춘다.
        if (execution == null) RefreshProgramme();
    }

    private void Update() => SynchronizeDay();

    internal void SynchronizeDay()
    {
        int day = GameStateManager.Instance.CurrentDay;
        if (currentDay != day)
        {
            currentDay = day;
            execution?.Cancel();
            SetPower(false);
        }
        // 상호작용이 쓰고 있는 방송은 그 상호작용이 끝난 뒤(ExecuteAsync의 finally)에 바꾼다.
        if (execution == null) RefreshProgramme();
    }

    private void OnDisable()
    {
        execution?.Cancel();
        SetPower(false);
        if (execution == null) ReleaseProgramme();
    }

    /// <summary>
    /// 꺼져 있던 TV를 켤 때만 주변 방송을 처음부터 다시 듣게 한다(웹 outside-tv.js open의 wasOff).
    /// 이미 켜진 TV에서 메뉴를 다시 열면 방송은 메뉴가 닫힌 뒤 멈춘 줄부터 이어진다.
    /// </summary>
    internal void TurnOnForMenu()
    {
        if (!IsPoweredOn && ambient != null) ambient.Restart(ambientBroadcast);
        SetPower(true);
    }

    internal void SetPower(bool value)
    {
        IsPoweredOn = value;
        if (powerVisual != null) powerVisual.SetActive(value);
        if (ambientBroadcast != null) ambientBroadcast.gameObject.SetActive(value);
    }

    public async UniTask ExecuteAsync(WorldInteractionActionContext context, CancellationToken token)
    {
        if (!CanExecute || context.ChooseOutsideChoices == null || context.PlayStudio == null)
            throw new InvalidOperationException("[HomeTV] 전원·방송 대상 또는 공통 상호작용 연결을 확인하세요.");
        SynchronizeDay();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, this.GetCancellationTokenOnDestroy());
        execution = lifetime;
        token = lifetime.Token;
        TurnOnForMenu();
        try
        {
            string id = programmeIdPrefix + currentDay;
            // 준비가 끝났으면 같은 프레임에 메뉴를 열고, 진행 중이면 새로 시작하지 않고 그 준비를 기다린다.
            // 이 상호작용이 끝날 때까지 보관한 방송은 바뀌거나 해제되지 않는다(SynchronizeDay·OnDisable 참고).
            var today = programme;
            var prepared = today.IsCompleted ? today.Result : await today.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            var selected = await context.ChooseOutsideChoices(menuSceneId, null, choice => choice != "watch" || prepared != null, token);
            token.ThrowIfCancellationRequested();
            switch (selected.Id)
            {
                case "watch":
                    if (prepared == null) throw new InvalidOperationException("[HomeTV] 준비되지 않은 방송을 선택했습니다.");
                    await context.PlayStudio(prepared.Sequence, token);
                    token.ThrowIfCancellationRequested();
                    // 웹의 day0_tv_seen에 해당하는 시청 기록. 메뉴 동작은 이 값과 무관하며 테스트 도구가 시청 상태 준비에 쓴다.
                    conditions.ApplyRequired("flag." + id + "_seen = true");
                    break;
                case "off":
                    SetPower(false);
                    break;
                case "cancel":
                    break;
                default:
                    throw new InvalidOperationException("[HomeTV] 알 수 없는 선택지: " + selected.Id);
            }
        }
        finally
        {
            execution = null;
            SynchronizeDay();
        }
    }

    /// <summary>오늘 방송 준비를 맞춘다. 비활성화·파괴된 TV는 보관한 방송을 놓는다.</summary>
    private void RefreshProgramme()
    {
        if (this == null || !isActiveAndEnabled) { ReleaseProgramme(); return; }
        if (programme != null && programme.Day == currentDay) return;
        ReleaseProgramme();
        programme = new ProgrammePreparation(currentDay, programmeIdPrefix + currentDay, PrepareProgramme);
    }

    private void ReleaseProgramme()
    {
        var released = programme;
        programme = null;
        released?.Dispose();
    }

    /// <summary>
    /// 하루치 방송 준비 한 건. 준비한 방송(Addressables 핸들)은 Dispose까지 보관해 메뉴를 다시 열거나 방송을 본 뒤에도 쓴다.
    /// 방송이 없거나 준비에 실패하면 결과는 null이고 그날은 다시 시도하지 않는다. 집에 다시 들어오거나 날짜가 바뀌면 새로 준비한다.
    /// </summary>
    private sealed class ProgrammePreparation : IDisposable
    {
        public readonly int Day;
        private readonly CancellationTokenSource cancellation = new();
        private readonly UniTask<StudioPlaybackService.PreparedSequence> task;
        private StudioPlaybackService.PreparedSequence result;
        private bool disposed;

        public ProgrammePreparation(int day, string id,
            Func<string, CancellationToken, UniTask<StudioPlaybackService.PreparedSequence>> prepare)
        {
            Day = day;
            task = RunAsync(id, prepare).Preserve();
        }

        public bool IsCompleted => task.Status != UniTaskStatus.Pending;
        public StudioPlaybackService.PreparedSequence Result => result;

        /// <summary>진행 중인 준비를 기다린다. 기다리는 쪽이 취소돼도 준비는 계속된다.</summary>
        public UniTask<StudioPlaybackService.PreparedSequence> WaitAsync(CancellationToken token) =>
            IsCompleted ? UniTask.FromResult(result) : task.AttachExternalCancellation(token);

        private async UniTask<StudioPlaybackService.PreparedSequence> RunAsync(string id,
            Func<string, CancellationToken, UniTask<StudioPlaybackService.PreparedSequence>> prepare)
        {
            StudioPlaybackService.PreparedSequence value;
            try { value = await prepare(id, cancellation.Token); }
            catch (OperationCanceledException) { return null; }
            catch (Exception error)
            {
                Debug.LogWarning("[HomeTV] 방송 준비 실패: " + id + " · " + error.Message);
                return null;
            }
            // 준비 도중 놓였으면(날짜 변경·비활성화) 받은 방송을 바로 돌려준다.
            if (disposed) { value?.Dispose(); return null; }
            result = value;
            return value;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            cancellation.Cancel();
            cancellation.Dispose();
            result?.Dispose();
            result = null;
        }
    }
}
