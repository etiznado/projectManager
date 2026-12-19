using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Components.Pages;

public partial class OpenFronts
{
    private enum CollaborationAction { Share, Comments, Join }

    private int? currentPersonId;
    private bool canJoin;
    private CollaborationAction? collaborationAction;
    private CardEdit? collaborationCard;
    private string? collaborationTrigger;
    private bool collaborationBusy;
    private bool collaborationReady;
    private string? collaborationError;
    private int? joinId;
    private IReadOnlyList<OpenFrontPerson> shareOptions = [];
    private readonly HashSet<int> shareSelection = [];
    private List<OpenFrontCommentEntry> comments = [];
    private string commentDraft = "";
    private IReadOnlyList<MentionOption> mentionOptions = [];
    private readonly HashSet<int> mentioned = [];
    private OpenFrontCommentEntry? replyTo;
    private int? highlightCommentId;
    private bool focusComment;
    private long? openedNotice;

    [SupplyParameterFromQuery(Name = "aviso")] public long? NoticeId { get; set; }

    protected override async Task OnParametersSetAsync()
    {
        if (openedNotice == NoticeId) return;
        openedNotice = NoticeId;
        if (NoticeId is not long id) return;
        ResetCollaboration();
        var target = await Notifications.FindTargetAsync(id);
        if (NoticeId != id || refresh.IsDisposed) return;
        if (target is { Kind: NotificationKind.FrontComment, CommentId: int commentId } &&
            cards.SingleOrDefault(card => card.Front.Id == target.ResourceId) is { } card)
        {
            highlightCommentId = commentId;
            await OpenCardCollaborationAsync(card, CollaborationAction.Comments, CommentsTrigger(card.Front.Id));
            if (comments.Any(comment => comment.Id == commentId))
            {
                focusComment = true;
                return;
            }
        }
        ResetCollaboration();
        feedback = NotificationService.Unavailable;
    }

    private string? CollaborationTitle => collaborationAction switch
    {
        CollaborationAction.Share => "Compartir frente",
        CollaborationAction.Comments => "Comentarios",
        CollaborationAction.Join => "Unirme a un frente",
        _ => null
    };

    private static string CommentsTrigger(int frontId) => $"front-comments-{frontId}";
    private static string ShareTrigger(int frontId) => $"front-share-{frontId}";

    private void OpenJoin()
    {
        if (!canJoin) return;
        collaborationAction = CollaborationAction.Join;
        collaborationTrigger = "front-join";
        collaborationError = null;
        joinId = null;
    }

    private Task OpenCommentsAsync(CardEdit card)
    {
        highlightCommentId = null;
        return OpenCardCollaborationAsync(card, CollaborationAction.Comments, CommentsTrigger(card.Front.Id));
    }

    private Task OpenShareAsync(CardEdit card) =>
        OpenCardCollaborationAsync(card, CollaborationAction.Share, ShareTrigger(card.Front.Id));

    private async Task OpenCardCollaborationAsync(CardEdit card, CollaborationAction action, string trigger)
    {
        if (!cards.Contains(card)) return;
        collaborationCard = card;
        collaborationAction = action;
        collaborationTrigger = trigger;
        await LoadCollaborationAsync();
    }

    private Task LoadCollaborationAsync() => RunCollaborationAsync(async (actor, token) =>
    {
        if (collaborationCard is not { } card) return;
        if (collaborationAction == CollaborationAction.Share)
            shareOptions = await Service.ListShareOptionsAsync(actor, card.Front.Id);
        else
        {
            comments = (await Service.ListCommentsAsync(actor, card.Front.Id)).ToList();
            mentionOptions = await Service.CommentMentionOptionsAsync(actor, card.Front.Id);
        }
        if (!token.IsCancellationRequested) collaborationReady = true;
    });

    private void ToggleSelection(int personId, bool selected)
    {
        if (selected) shareSelection.Add(personId);
        else shareSelection.Remove(personId);
    }

    private Task ShareAsync() => RunCollaborationAsync(async (actor, token) =>
    {
        if (collaborationCard is not { } card) return;
        await Service.AddCollaboratorsAsync(actor, card.Front.Id, shareSelection.ToArray());
        if (token.IsCancellationRequested) return;
        ResetCollaboration();
        feedback = "Frente compartido.";
    });

    private Task PostCommentAsync() => RunCollaborationAsync(async (actor, token) =>
    {
        if (collaborationCard is not { } card) return;
        var comment = await Service.AddCommentAsync(actor, card.Front.Id, commentDraft, mentioned, replyTo?.Id);
        if (token.IsCancellationRequested) return;
        comments.Add(comment);
        commentDraft = "";
        mentioned.Clear();
        replyTo = null;
    });

    private void SelectMention(MentionOption person) => mentioned.Add(person.Id);

    private Task JoinAsync() => RunCollaborationAsync(async (actor, token) =>
    {
        if (joinId is null or <= 0) { collaborationError = "Escribe el ID del frente."; return; }
        var front = await Service.JoinAsAdministratorAsync(actor, joinId.Value);
        if (token.IsCancellationRequested) return;
        if (cards.All(card => card.Front.Id != front.Id))
        {
            cards.Add(new CardEdit(front));
            SortCards();
        }
        ResetCollaboration();
        feedback = "Te uniste al frente.";
    });

    private async Task RunCollaborationAsync(Func<ClaimsPrincipal, CancellationToken, Task> operation)
    {
        if (collaborationBusy || collaborationAction is null) return;
        var ran = await refresh.TryRunAsync(async token =>
        {
            collaborationBusy = true;
            collaborationError = null;
            try
            {
                await operation(await Access.UserAsync(), token);
            }
            catch (OpenFrontUnavailableException ex) when (!token.IsCancellationRequested)
            {
                if (collaborationCard is { } card)
                {
                    cards.Remove(card);
                    RemoveUnavailableSelection();
                }
                else collaborationError = ex.Message;
            }
            catch (UnauthorizedAccessException) when (!token.IsCancellationRequested)
            {
                ClearSessionCards();
            }
            catch (ArgumentException ex) when (!token.IsCancellationRequested)
            {
                collaborationError = ex.Message;
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested) return;
                Logger.LogWarning(ex, "Unable to complete a Radar collaboration operation.");
                collaborationError = "No se pudo completar la operación. Vuelve a intentarlo.";
            }
            finally { collaborationBusy = false; }
        });
        if (!ran && !refresh.IsDisposed && collaborationAction is not null)
            collaborationError = "Radar se está actualizando. Vuelve a intentarlo.";
    }

    private void ClearSessionCards()
    {
        cards.Clear();
        currentPersonId = null;
        canJoin = false;
        ResetCollaboration();
        feedback = null;
        loadError = "Vuelve a iniciar sesión para ver Radar.";
    }

    private void RemoveUnavailableSelection()
    {
        ResetCollaboration();
        feedback = "El frente ya no está disponible.";
    }

    private void CloseCollaboration()
    {
        if (!collaborationBusy) ResetCollaboration();
    }

    private void ResetCollaboration()
    {
        collaborationAction = null;
        collaborationCard = null;
        collaborationReady = false;
        collaborationError = null;
        shareOptions = [];
        shareSelection.Clear();
        comments = [];
        commentDraft = "";
        mentionOptions = [];
        mentioned.Clear();
        replyTo = null;
        highlightCommentId = null;
        focusComment = false;
        joinId = null;
    }
}
