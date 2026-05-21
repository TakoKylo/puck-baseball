namespace PuckBaseball
{
    // Type tag for the user-built field zones. The MonoBehaviour that reacts
    // to ball entries (ZoneDetector) is server-only, but StadiumReplacer
    // (shared) tags zones during stadium load and needs to reference the enum.
    public enum ZoneType { HomeRun, FoulOOB }
}
