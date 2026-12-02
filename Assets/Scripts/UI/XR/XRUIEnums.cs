namespace SkullXrRendererNKR.UI.XR
{
    // Listy rozwijane komponentów UI w goglach (XRActionButton, XRValueSlider, XRDynamicList,
    // XRStatusText, XRShowWhen). UWAGA: Unity zapisuje wybraną wartość w prefabie jako LICZBĘ —
    // nowe pozycje dopisuj zawsze NA KOŃCU, inaczej przyciski w prefabach po cichu zmienią akcję.

    /// <summary>Co robi przycisk z komponentem XRActionButton.</summary>
    public enum XRAction
    {
        None = 0,

        // Narzędzia
        ToolMove = 1,
        ToolPick = 2,
        ToolCut = 3,
        ToolRestore = 4,
        ToolRemoveObject = 5,
        ToolTunnel = 6,
        ToolInspect = 7,

        // Edycja
        Undo = 20,
        UndoAllCuts = 21,
        ShowAll = 22,
        Recalculate = 23,
        SetAside = 24,          // pyta o potwierdzenie
        MoveToBin = 25,         // pyta o potwierdzenie
        Confirm = 26,           // potwierdza oczekującą akcję (Set aside / Move to bin)
        CancelConfirm = 27,     // rezygnuje z oczekującej akcji
        IslandPrevious = 28,
        IslandNext = 29,
        CancelOperation = 30,   // przerywa długą operację (to samo co Cancel przy pierścieniu)

        // Stan i okna
        LockAll = 40,           // przełącznik
        Voice = 41,             // przełącznik: komendy głosowe słuchają tylko, gdy włączony
        TogglePanel = 42,       // pokaż / schowaj near menu
        PinPanel = 43,          // przełącznik: near menu stoi w miejscu / podąża za głową
        ResetModelPosition = 44,

        // Widok
        ClipEnabled = 60,       // przełącznik
        ClipAxisNext = 61,      // cyklicznie: lewo-prawo, góra-dół, przód-tył
        ClipCenter = 62,        // „Center and straighten”
        SoftTissue = 63,        // przełącznik „Also show soft tissue”
        InvertSelection = 64,   // przełącznik „Invert: hide selected structure”
        EmptySpaceSkipping = 65,// przełącznik
        QualityAuto = 66,
        QualityHigh = 67,
        QualityMedium = 68,
        QualityLow = 69,
        VesselColorsReset = 70,
        FineMode = 71,          // przełącznik: wspólny tryb Fine dla wszystkich suwaków (nagłówek panelu)
    }

    /// <summary>Którą wartość ustawia suwak z komponentem XRValueSlider.</summary>
    public enum XRValue
    {
        None = 0,
        BrushSize = 1,
        CutThreshold = 2,
        MaxCutDepth = 3,
        WindowCenter = 10,
        WindowWidth = 11,
        WindowLower = 12,
        WindowUpper = 13,
        VesselHueLow = 14,
        VesselHueHigh = 15,
        ClipPosition = 20,
        ClipTilt = 21,
        ClipRotation = 22,
        SurfaceThreshold = 30,
        VisibleMaterial = 31,
        BoneThreshold = 40,
        SeparationRadius = 41,
        EdgeExpansion = 42,
    }

    /// <summary>Jaką listę pokazuje XRDynamicList.</summary>
    public enum XRListKind
    {
        Islands = 0,           // wszystkie ID wysp; klik = pokaż tylko tę wyspę
        Objects = 1,           // obiekty w scenie: widoczność, Lock, nałóż/odsuń (kosz)
        UndoHistory = 2,       // kroki do cofnięcia (tylko podgląd)
        WorkspacePresets = 3,  // klik = wczytaj preset
        WindowPresets = 4,
        VesselPresets = 5,
    }

    /// <summary>Co pokazuje XRStatusText.</summary>
    public enum XRStatusSource
    {
        InspectResult = 0,     // wynik narzędzia Inspect
        PickedStructure = 1,   // co jest wskazane Pickiem
        UndoNext = 2,          // co cofnie Undo
        StatusMessage = 3,     // ostatni komunikat (to samo co pasek stanu na PC)
        IsolatedIsland = 4,    // które ID jest pokazane
        ClipAxis = 5,          // aktualna oś przekroju
        PendingConfirm = 6,    // pytanie potwierdzenia, np. „Move to bin?”
        ActiveSlider = 7,      // nazwa i wartość suwaka, którym steruje głos „more / less”
        ActiveTool = 8,        // nazwa aktywnego narzędzia
    }

    /// <summary>Kiedy XRShowWhen pokazuje swój obiekt.</summary>
    public enum XRShowCondition
    {
        PendingConfirm = 0,
        NoPendingConfirm = 1,
        HasPickedStructure = 2,
        ToolIsInspect = 3,
        ToolIsBrush = 4,       // Cut, Restore albo Tunnel (suwak pędzla ma sens)
        Busy = 5,
        NotBusy = 6,
        ClipEnabled = 7,
        VoiceEnabled = 8,
    }
}
