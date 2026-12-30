using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MeepleBoard.Domain.Enums
{
    public enum GameSessionInviteStatus
    {
        Pending = 0,
        Accepted = 1,
        Declined = 2,
        /// <summary>Was in the session and left it (LeftAt). Matches already registered keep them.</summary>
        Left = 3,
        /// <summary>Removed by whoever organises while the session was open (LeftAt). May be invited again.</summary>
        Removed = 4
    }
}
