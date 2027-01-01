using UnityEngine;

namespace PuckBaseball
{
    // Pitching by hand, ported from PuckSlapball by lanedav51 (github.com/lanedav51/PuckSlapball) with
    // their permission. The pitcher has the ball at the end of the stick and holds a button to wind up, which
    // everyone can see. Then they swing, and let go in the swing: the ball leaves as fast as the stick, and where
    // the swing goes. The sort of pitch they chose decides how it flies.
    //
    // This file is what both sides need. The server's half is PitchingServer, the clients' are
    // PitchInput and PitchView.
    public static class Pitching
    {
        public readonly struct Sort
        {
            public readonly string Name, Does;
            public readonly float Speed;    // of what the swing is worth
            public readonly Vector2 Break;  // m/s² to the pitcher's left, and up

            public Sort(string name, string does, float speed, float left, float up)
            {
                Name = name;
                Does = does;
                Speed = speed;
                Break = new Vector2(left, up);
            }
        }

        // What a pitcher can choose from. Left and right are as the pitcher sees them.
        public static readonly Sort[] Sorts =
        {
            new Sort("Heater",  "fast and straight",  1.00f,  0f,  3.3f),
            new Sort("Hammer",  "drops",              0.86f,  0f, -6.0f),
            new Sort("Sweeper", "breaks left",        0.90f,  8f, -0.7f),
            new Sort("Tailer",  "breaks right",       0.90f, -8f, -0.7f),
            new Sort("Floater", "slow, to fool them", 0.68f,  0f,  0.0f),
        };
        public const float TakeDistance = 3.5f; // from the mound: this close, the pitcher gets the ball in hand
        public const int Floater = 4;
        public const byte NoSort = 255; // shot off the mound with the stick

        // One hold of the button is one windup, and one swing. The batter sees it for this long before the ball can
        // leave, and then it has to soon: seconds.
        public const float WindupSeconds = 0.7f, ReadySeconds = 2.5f;

        // m/s, on average between the hand and the plate. Slapball throws from 12 m away and this mound
        // is 19 m out, so the ball is faster here and takes about as long.
        private const float SLOWEST = 19f, FASTEST = 30f, LIMIT = 15f;
        private const float SWING_FROM = 8f, SWING_FULL = 26f; // m/s of the stick, towards the plate

        // How much of a full swing it was, 0 to 1.
        public static float Effort(float stickSpeed) => Mathf.InverseLerp(SWING_FROM, SWING_FULL, stickSpeed);

        public static float Speed(int sort, float effort, float tired) =>
            Mathf.Max(LIMIT, Mathf.Lerp(SLOWEST, FASTEST, effort) * Sorts[sort].Speed * (1f - 0.14f * tired));

        // Where a pitch goes, in fractions of the strike zone: where the swing goes, but far closer to the middle.
        // From the mound the zone is 4 degrees wide, and nobody can swing a stick that straight.
        // goes: in metres, see StickThrow. wild: -1 to 1 each. Flat out is hard to place, and so is anything with
        // a tired arm.
        public static Vector2 Target(Vector2 goes, float effort, float tired, Vector2 wild)
        {
            var target = new Vector2(Mathf.Clamp(-0.6f * goes.x, -1.9f, 1.9f), Mathf.Clamp(1.15f * (goes.y - 0.9f), -1.9f, 1.9f));
            return target + wild * (0.12f + 0.52f * Mathf.InverseLerp(0.7f, 1f, effort) + 0.52f * tired);
        }

        // How tired an arm is, 0 to 1, after this many pitches in a game: slower and wilder. An arm lasts
        // longer in a game of more than three innings.
        public static float Tired(int pitches, int innings) =>
            Mathf.InverseLerp(25f, 60f, pitches * 3f / Mathf.Max(3, innings));
    }

    // The strike zone. The server calls it and clients draw it. It faces the mound, and across is to
    // the pitcher's left.
    public static class StrikeZoneShape
    {
        public static readonly Vector3 Center = new Vector3(-0.474f, 1.2f, 0.54f);
        public static readonly Vector3 Half = new Vector3(0.65f, 0.75f, 0.5f);
        public static readonly Quaternion Rotation = Quaternion.Euler(0f, -44.87f, 0f);
        private static readonly Quaternion Inverse = Quaternion.Inverse(Rotation);

        public static Vector3 ToLocal(Vector3 world) => Inverse * (world - Center);

        // at: the middle of a ball in the plane of the frame, from the middle of the zone. Whatever touches the frame is
        // in the zone. Clients draw both so that it looks the same: the outer edge of the frame's line is the edge of
        // the zone, and the outer edge of the mark is that of the ball (PitchView).
        public static bool Touches(Vector3 at, float radius)
        {
            float across = Mathf.Max(0f, Mathf.Abs(at.x) - Half.x), up = Mathf.Max(0f, Mathf.Abs(at.y) - Half.y);
            return across * across + up * up <= radius * radius;
        }

        // Across and up from the middle of the zone: 1 is the edge.
        public static Vector3 PointAt(float across, float up) =>
            Center + Rotation * new Vector3(across * Half.x, up * Half.y, 0f);

        public static Vector2 Fractions(Vector3 world)
        {
            Vector3 local = ToLocal(world);
            return new Vector2(local.x / Half.x, local.y / Half.y);
        }
    }

    // The button that holds the ball on the stick, the pitcher's and a fielder's. Dropped: a menu opened or the like,
    // so it isn't a throw.
    public enum Grip : byte { Released, Held, Dropped }

    // What the pitcher does with the ball, for everyone. The last four only matter to the pitcher: why the ball is
    // still there.
    public enum WindupStage : byte
    {
        None,
        WindingUp,  // for Pitching.WindupSeconds
        Ready,      // the ball can leave any moment
        Spent,      // swung without letting go, or waited too long. They have to let go before they can wind up again
        TooSoon,    // swung or let go before they were ready
        NoSwing,    // let go without a swing
        FacesBase,  // a swing throws the ball there, without a windup
    }

    // Played: the pitch is over, but the batter is still in the box, because the ball goes foul or the pitcher
    // has thrown it to a base. Versions that don't know it only have to see that it isn't None.
    public enum PitchStage : byte { None, Ready, Flying, Played }

    // Message names, and the first byte of View. Older versions of the mod ignore both messages.
    public static class PitchProtocol
    {
        // Client to server, when one of them changes: grip, sort. Also the answer to the first View: it
        // tells the server that this client pitches by hand. Fielders tell their grip only to a server with ByButton.
        public const string Hand = "baseball:PitchHand";
        public const string View = "baseball:PitchView"; // server to clients

        // State: stage, who has the ball on their stick, how tired the pitcher is (0 to 100), tenths of a second until
        // they may pitch, ByButton and the like, WindupStage
        public const byte State = 0;
        public const byte Thrown = 1;   // sort or NoSort, m/s as it left the hand
        public const byte Crossed = 2;  // where it came past the plate: metres across and up from the middle of the zone

        public const ulong Nobody = ulong.MaxValue;
        // What the server does, which older ones don't
        public const byte BySwing = 1;  // only from 8b1bb08 to 415b977: a swing throws the ball, without a button
        public const byte LongReach = 2; // the wheel moves the bat further out than it did before (Batting.Choke)
        public const byte ByButton = 4; // the button holds the ball, also for fielders, and a pitch needs a windup
    }
}
